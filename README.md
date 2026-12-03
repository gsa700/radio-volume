# Radio Volume

A tiny Windows system-tray volume control for **radios with USB audio**. Each radio's
USB audio input gets its own named slider, mute button and level meter, right by the
clock, separate from the system volume.

![The Radio Volume panel](docs/panel.png) &nbsp; ![Tray icon states](docs/tray.png)

> **Why it exists:** a radio with a USB audio output (here a Kenwood TM-D750) shows up
> in Windows as a *recording* device. Windows can play it through your speakers with
> its built-in "Listen to this device" option, but the level control for that is buried
> three dialogs deep. Full mixers such as Voicemeeter solve it, and are far more than
> this one job needs. Radio Volume is only the missing volume knob.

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
- **Per radio** (the gear on its strip): **Rename**, change its **Input device**, **Move
  left / right**, **Remove**. The first strip is the one the tray icon shows and the
  wheel over the tray icon controls, so move your main radio there.

Any Windows recording device works. The list is kept in
`%APPDATA%\RadioVolume\settings.json`. Each radio needs its own Listen setup, below.

## How the audio gets to your speakers

Radio Volume does **not** carry audio. Windows does, with its own Listen feature, and the
app controls that input's level. Set Listen up once:

1. Open Recording devices (from a strip's gear menu or the tray menu, or Win+R and
   `mmsys.cpl`).
2. On the **Recording** tab, double-click the radio's USB audio device.
3. On the **Listen** tab, tick **Listen to this device**, choose your speakers or audio
   interface under **Playback through this device**, and click Apply.

Listen adds a little delay (around a tenth of a second). That is fine for listening to
receive audio.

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
