# Radio Volume

A tiny Windows system-tray volume control for **radios with USB audio**. Each radio's
USB audio input gets its own named slider, mute button and level meter, right by the
clock, separate from the system volume.

![The Radio Volume panel](docs/panel.png) &nbsp; ![Tray icon states](docs/tray.png)

> **Why it exists:** a radio with a USB audio output (here a Kenwood TM-D750) shows up
> in Windows as a *recording* device. Windows can play it through your speakers with
> its built-in "Listen to this device" option, but the level control for that is buried
> three dialogs deep, and Listen can stay silent after the radio is switched off and on.
> Full mixers such as Voicemeeter solve it, and are far more than this one job needs.
> Radio Volume plays the radio through your speakers and gives it a volume knob.

## What it does

- **Panel** (left-click the icon): one strip per radio, side by side. Each strip has the
  radio's name, a vertical slider, a live level meter, the percent, a mute button, and a
  gear for that radio's own settings.
- **Tray icon:** a little radio whose face shows the first radio's level as a bar, an X
  when muted, and dims when that radio is off or unplugged. Its tooltip lists every radio.
- **Mouse wheel:** changes the level of whichever strip the pointer is over, or of the
  first radio while the pointer rests on the tray icon. One notch is 2%.
- **Keys** (panel open): arrows, Page Up/Down, Home/End move the slider; Tab moves to the
  next radio; `M` mutes; `Esc` closes.
- **Right-click menu:** Add radio, Start with Windows, Recording devices, Exit.

Radios can be switched off and on freely; the app reconnects by itself.

## Several radios

- **Add:** right-click the tray icon, open **Add radio** and pick the radio's input. You
  are asked for a name; keep it short (it sits above the slider).
- **Per radio** (the gear on its strip): **Rename**, change its **Input device**, choose
  what to **Play through**, **Move left / right**, **Remove**. The first strip is the one
  the tray icon shows and the wheel over the tray icon controls, so move your main radio
  there.

Any Windows recording device works. The list is kept in
`%APPDATA%\RadioVolume\settings.json`.

## How the audio gets to your speakers

Open a strip's gear, choose **Play through** and pick your speakers or audio interface.
Radio Volume then carries that radio's audio to the output itself:

- It starts again by itself when the radio, or the output, is switched off and on.
- The delay is roughly 60 ms.
- The radio and the output run on separate clocks; the app corrects for the drift, so
  there are no periodic clicks.
- The strip's slider and mute still set the level: they control the input's Windows
  level, which the audio passes through.

New radios start with **Play through** set to **Off**.

### If you used Windows' "Listen to this device"

Turn it off, or you will hear the radio twice, slightly apart: open Recording devices
(from the gear or the tray menu), double-click the radio's input, and on the **Listen**
tab untick **Listen to this device**.

Listen still works with Play through set to Off, if you prefer it. It adds more delay
(around a tenth of a second) and may not restart after the radio is power cycled.

## Troubleshooting

`%APPDATA%\RadioVolume\log.txt` records each start, each radio connecting or dropping
out, the audio starting and stopping, and the reason. A line such as
`audio buffer 23 ms (low 18), 0 dropouts, 0 trims` is the audio path's health.

### Kenwood TM-D750 settings

No audio arrives over USB until the radio is told to send it:

| Menu | Setting | Value |
|------|---------|-------|
| 981  | USB Audio In/Out | **AF** (Off disables USB audio entirely) |
| 913  | USB Audio Output Level | 1 to 7; start in the middle |
| 980  | USB Function | **COM+AF In/Out** (the default) |

Use the USB connector on the **main unit**; the one on the operation panel carries no
audio. In Windows the radio appears as `Microphone (ADC1.0)`. If it is plugged in the
first time Radio Volume starts, it is added automatically as "TM-D750".

## Make the icon visible (Windows 11)

Windows 11 can hide new tray icons under the `^` arrow. To keep it on the taskbar:

**Settings → Personalization → Taskbar → Other system tray icons →** turn
**RadioVolume** **On**.

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download). Running the built exe
needs the .NET 10 Desktop Runtime, which the SDK includes.

```powershell
.\build.ps1            # build, install to %LOCALAPPDATA%\Programs\RadioVolume, relaunch
.\build.ps1 -NoDeploy  # just build into dist\
```

`RadioVolume.exe --audiotest file.txt` runs the audio chain on a synthetic tone and noise,
with no devices and no sound, and writes PASS or FAIL lines for level, dropouts and clock
drift. Run it after touching `Passthrough.cs`.

`make_ico.ps1` redraws `app.ico`. `RadioVolume.exe --snapshot file.png` renders the panel
and the tray icon states to image files, which is how the pictures above were made.

Built with C#, Windows Forms and [NAudio](https://github.com/naudio/NAudio).

## Uninstall

Untick **Start with Windows**, choose **Exit**, then delete
`%LOCALAPPDATA%\Programs\RadioVolume` and `%APPDATA%\RadioVolume`. Turn off **Listen to
this device** if you no longer want the radio played through your speakers.

## License

Copyright (C) 2026 David Erickson.

Radio Volume is free software: you can redistribute it and/or modify it under the terms
of the GNU General Public License, version 3 or (at your option) any later version. It
comes with no warranty. See [LICENSE](LICENSE).
