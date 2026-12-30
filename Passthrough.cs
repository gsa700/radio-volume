// Radio Volume - tray volume control for radios with USB audio
// Copyright (C) 2026 David Erickson
// SPDX-License-Identifier: GPL-3.0-or-later
//
// This program is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. It is distributed WITHOUT ANY WARRANTY; see the
// LICENSE file for details.

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RadioVolume;

/// <summary>
/// Carries one radio's audio from its input to an output device, in place of Windows' "Listen to this
/// device". The input's own Windows level and mute still apply, so the strip's slider controls what is heard.
/// </summary>
sealed class Passthrough : IDisposable
{
    const int TargetMs = 20;        // audio left in the buffer after each output request: the safety margin
    const int MaxMs = 150;          // beyond this the buffer is trimmed back to the target
    const int CaptureMs = 10, OutputMs = 20;

    const int StartTimeoutMs = 5000, StopTimeoutMs = 2000;

    // Everything audio is created, run and released on background threads of its own, never the window's
    // thread. Windows ties objects made on the window thread to it, so every audio call (hundreds a second)
    // would be routed through that thread: it cost half a CPU core and could stall the whole app.
    readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    readonly object _gate = new();
    MMDevice? _inputDevice, _outputDevice;
    WasapiCapture? _capture;
    WasapiOut? _output;
    DriftBuffer? _buffer;
    volatile bool _disposed;

    /// <summary>Raised on the UI thread when either end stops by itself (device unplugged, format changed).</summary>
    public event Action<string>? Stopped;

    /// <summary>For the log: the formats at each end.</summary>
    public string Description { get; private set; } = "";

    /// <summary>Starts carrying audio between the two devices, given by their Windows endpoint IDs.</summary>
    public Passthrough(string inputId, string outputId)
    {
        Exception? error = null;
        var worker = OnAudioThread(() =>
        {
            try { lock (_gate) Build(inputId, outputId); }
            catch (Exception ex) { error = ex; }
        });
        if (!worker.Join(StartTimeoutMs))
        {
            Dispose();   // released in the background once the stuck start returns
            throw new TimeoutException("the audio devices did not respond");
        }
        if (error != null)
        {
            Dispose();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    static Thread OnAudioThread(Action action)
    {
        var thread = new Thread(() => action()) { IsBackground = true, Name = "RadioVolume audio" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return thread;
    }

    void Build(string inputId, string outputId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var input = _inputDevice = enumerator.GetDevice(inputId);
        var output = _outputDevice = enumerator.GetDevice(outputId);

        _capture = new WasapiCapture(input, true, CaptureMs);
        var inFormat = _capture.WaveFormat;
        var buffer = _buffer = new DriftBuffer(inFormat, TargetMs, MaxMs);
        _capture.DataAvailable += (_, e) => buffer.Write(e.Buffer, e.BytesRecorded);
        _capture.RecordingStopped += (_, e) => OnStopped("input", e.Exception);

        int outRate;
        using (var client = output.AudioClient) outRate = client.MixFormat.SampleRate;

        ISampleProvider chain = buffer;
        if (chain.WaveFormat.Channels == 1) chain = new MonoToStereoSampleProvider(chain);
        if (chain.WaveFormat.SampleRate != outRate) chain = new WdlResamplingSampleProvider(chain, outRate);
        Description = $"{inFormat.SampleRate} Hz {inFormat.Channels} ch in, {outRate} Hz {chain.WaveFormat.Channels} ch out";

        _output = new WasapiOut(output, AudioClientShareMode.Shared, true, OutputMs);
        _output.PlaybackStopped += (_, e) => OnStopped("output", e.Exception);
        _output.Init(new SampleToWaveProvider(chain));
        _output.Play();
        _capture.StartRecording();
    }

    public string Stats() => _buffer?.Stats ?? "";

    /// <summary>Called on an audio thread; passes the news to the UI thread.</summary>
    void OnStopped(string end, Exception? error)
    {
        if (_disposed) return;
        string reason = error == null ? $"{end} stopped" : $"{end} failed: {error.GetType().Name}: {error.Message}";
        void Raise() { if (!_disposed) Stopped?.Invoke(reason); }
        if (_ui != null) _ui.Post(_ => Raise(), null); else Raise();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var worker = OnAudioThread(() =>
        {
            lock (_gate)
            {
                try { _capture?.Dispose(); } catch { }
                try { _output?.Dispose(); } catch { }
                try { _inputDevice?.Dispose(); } catch { }
                try { _outputDevice?.Dispose(); } catch { }
            }
        });
        // Normally this takes a few milliseconds. If a device has stopped answering, carry on without it.
        worker.Join(StopTimeoutMs);
    }
}

/// <summary>
/// Runs the same chain the live path uses (buffer, mono to stereo, resampler) on a synthetic tone and noise,
/// simulating the two devices' timing, and reports the levels that come out.
/// </summary>
static class AudioSelfTest
{
    public static string Run()
    {
        var report = new System.Text.StringBuilder();
        foreach (int outRate in new[] { 48000, 96000, 44100 })
            foreach (bool noise in new[] { false, true })
                foreach (double clockError in new[] { 0.0, 0.0005, -0.0005 })
                    report.AppendLine(Case(48000, outRate, noise, clockError));
        return report.ToString();
    }

    static string Case(int inRate, int outRate, bool noise, double clockError)
    {
        var buffer = new DriftBuffer(WaveFormat.CreateIeeeFloatWaveFormat(inRate, 1), 20, 150);
        ISampleProvider chain = new MonoToStereoSampleProvider(buffer);
        if (outRate != inRate) chain = new WdlResamplingSampleProvider(chain, outRate);

        var random = new Random(1);
        const float amplitude = 0.3f;
        int block = inRate / 100;                              // the radio delivers 10 ms blocks
        int request = (int)(outRate * 0.023) * 2;              // the output asks for about 23 ms, stereo
        var bytes = new byte[block * 4];
        var output = new float[request];
        double phase = 0, inClock = 0, outClock = 0;
        float peak = 0; double sumSquares = 0; long samples = 0; int nans = 0;
        const double seconds = 60;

        while (outClock < seconds)
        {
            // Feed every input block that is due before the next output request.
            while (inClock <= outClock)
            {
                for (int i = 0; i < block; i++)
                {
                    float v = noise ? (float)(random.NextDouble() * 2 - 1) * amplitude : (float)Math.Sin(phase) * amplitude;
                    phase += 2 * Math.PI * 1000 / inRate;
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), v);
                }
                buffer.Write(bytes, bytes.Length);
                inClock += 0.010 * (1 + clockError);
            }
            int got = chain.Read(output, 0, request);
            outClock += got / 2 / (double)outRate;
            if (outClock < 2) continue;                         // skip the start-up
            for (int i = 0; i < got; i++)
            {
                float v = output[i];
                if (float.IsNaN(v) || float.IsInfinity(v)) { nans++; continue; }
                if (Math.Abs(v) > peak) peak = Math.Abs(v);
                sumSquares += v * v; samples++;
            }
        }
        double rms = Math.Sqrt(sumSquares / Math.Max(1, samples));
        // The output must never be louder than the input (a little overshoot from resampling is allowed),
        // a tone must keep its level, and nothing may drop out.
        bool ok = nans == 0 && peak <= amplitude * (noise ? 1.4 : 1.05) && buffer.Underruns == 0 && buffer.Trims == 0
                  && (noise || Math.Abs(rms - amplitude / Math.Sqrt(2)) < 0.01);
        return $"{(ok ? "PASS" : "FAIL")} {inRate}->{outRate} {(noise ? "noise" : "tone ")} clock {clockError * 1e6,5:0} ppm: " +
               $"in peak {amplitude:0.000}, out peak {peak:0.000}, out rms {rms:0.000}, bad samples {nans}, {buffer.Stats}";
    }
}

/// <summary>
/// The buffer between the radio and the output. The two devices run on separate clocks that drift apart, so
/// audio is read out very slightly faster or slower (at most half a percent) to hold the buffer near its
/// target. That keeps the delay constant with no clicks from the buffer running dry or overflowing.
/// </summary>
sealed class DriftBuffer : ISampleProvider
{
    readonly object _gate = new();
    readonly float[] _ring;             // interleaved frames
    readonly int _channels, _capacity, _target, _max, _bytesPerSample, _rate;
    readonly bool _isFloat;
    int _read, _count;                  // in frames
    double _frac, _ratio = 1.0;
    bool _priming = true;

    public long Underruns, Trims;
    public WaveFormat WaveFormat { get; }

    public DriftBuffer(WaveFormat input, int targetMs, int maxMs)
    {
        _isFloat = input.Encoding == WaveFormatEncoding.IeeeFloat && input.BitsPerSample == 32;
        bool isPcm16 = input.Encoding == WaveFormatEncoding.Pcm && input.BitsPerSample == 16;
        if (!_isFloat && !isPcm16) throw new NotSupportedException($"Input format not supported: {input}");

        _bytesPerSample = input.BitsPerSample / 8;
        _channels = input.Channels;
        _rate = input.SampleRate;
        _target = _rate * targetMs / 1000;
        _max = _rate * maxMs / 1000;
        _capacity = _max * 2;
        _ring = new float[_capacity * _channels];
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_rate, _channels);
    }

    public int BufferedMs { get { lock (_gate) return _count * 1000 / _rate; } }

    public string Stats =>
        $"buffer {BufferedMs} ms (low {TakeLowMs()}), {Underruns} dropouts, {Trims} trims, " +
        $"largest request {LargestReadMs} ms, largest block in {LargestWriteMs} ms";

    // For the log: the lowest fill since last asked, and the largest single read and write seen.
    int _low = int.MaxValue, _largestRead, _largestWrite;
    public int TakeLowMs() { lock (_gate) { int low = _low == int.MaxValue ? _count : _low; _low = int.MaxValue; return low * 1000 / _rate; } }
    public int LargestReadMs { get { lock (_gate) return _largestRead * 1000 / _rate; } }
    public int LargestWriteMs { get { lock (_gate) return _largestWrite * 1000 / _rate; } }

    /// <summary>Called on the capture thread with a block of audio from the radio.</summary>
    public void Write(byte[] data, int bytes)
    {
        int frames = bytes / (_bytesPerSample * _channels);
        int i = 0;
        lock (_gate)
        {
            if (frames > _largestWrite) _largestWrite = frames;
            for (int f = 0; f < frames; f++)
            {
                if (_count == _capacity) { _read = (_read + 1) % _capacity; _count--; }
                int w = (_read + _count) % _capacity * _channels;
                for (int ch = 0; ch < _channels; ch++, i += _bytesPerSample)
                    _ring[w + ch] = _isFloat ? BitConverter.ToSingle(data, i) : BitConverter.ToInt16(data, i) / 32768f;
                _count++;
            }
            if (_count > _max)
            {
                int drop = _count - _target;
                _read = (_read + drop) % _capacity;
                _count -= drop;
                Trims++;
            }
        }
    }

    /// <summary>Called on the output thread. Always fills the request, with silence when there is no audio.</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / _channels, n = 0;
        lock (_gate)
        {

            for (; n < frames; n++)
            {
                if (_priming)
                {
                    // Wait for the target plus what this request is about to take, so the first read
                    // after a start or a dropout does not drain the buffer straight away.
                    if (_count < _target + (frames - n)) break;
                    _priming = false; _frac = 0; _ratio = 1.0;
                }
                if (_count < 2) { _priming = true; Underruns++; break; }

                int a = _read * _channels, b = (_read + 1) % _capacity * _channels, o = offset + n * _channels;
                float t = (float)_frac;
                for (int ch = 0; ch < _channels; ch++)
                    // Clamped to full scale as a last line of defence: nothing here may ever be louder than that.
                    buffer[o + ch] = Math.Clamp(_ring[a + ch] + (_ring[b + ch] - _ring[a + ch]) * t, -1f, 1f);

                // Move on by the read speed, carrying only the fraction, so t always stays between 0 and 1.
                // (Stepping by at most one frame here let the fraction creep past 1 and overdrive the output.)
                _frac += _ratio;
                int step = (int)_frac;
                _frac -= step;
                if (step > _count) step = _count;
                _read = (_read + step) % _capacity;
                _count -= step;
            }
            // Steer the read speed towards whatever leaves the target amount in the buffer after each
            // request (its low point), slowly enough to be inaudible.
            if (!_priming)
            {
                double error = (_count - _target) / (double)_target;
                double desired = 1.0 + Math.Clamp(error * 0.002, -0.005, 0.005);
                _ratio += (desired - _ratio) * 0.02;
            }
            if (frames > _largestRead) _largestRead = frames;
            if (!_priming && _count < _low) _low = _count;
        }
        Array.Clear(buffer, offset + n * _channels, (frames - n) * _channels);
        return count;
    }
}
