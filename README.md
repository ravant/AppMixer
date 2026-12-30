# App Mixer

A small audio mixer for Windows that gives every app its own channel. Channels appear when an app makes sound and go away when it closes or has been silent for 30 seconds, so your game, music, stream and voice chat each get their own fader.

Each channel has:

- a volume fader (0 to 100, matching the Windows volume mixer)
- a pan knob
- a mute button
- a stereo level meter

A Master channel controls your default output device.

## Run it

You need 64-bit Windows 11. Download the exe from the [latest release](https://github.com/ravant/AppMixer/releases/latest) and run it, or build it yourself as described below. The exe is unsigned, so Windows may show a SmartScreen warning the first time. It uses the .NET Framework that comes with Windows, so there is nothing else to install.

## Controls

| Action | Result |
| --- | --- |
| Drag or scroll on a fader or knob | Adjust it |
| Double-click a fader | Back to 100 |
| Double-click a pan knob | Back to centre |
| Arrow keys, Page Up, Page Down | Adjust the focused control |
| **Show silent apps** | Show apps that have been silent for 30 seconds or have not played anything yet, and apps that only listen to the output, such as visualizers and recorders |
| **Keep on top** | Keep the mixer above other windows |

Pan settings and the window position are saved in `mixer-settings.txt` next to the exe. Windows remembers each app's volume.

## Limits

- **A browser is one channel.** Windows reports all of a browser's tabs as a single source.
- **Pan is balance.** Panning left turns down the right side. It does not move the right side's sound to the left.
- **Exclusive full-screen games** may cover the mixer even with Keep on top enabled. Borderless and windowed games should be fine.
- **The Master meter** can show the level before the main volume is applied, depending on the audio device.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This uses the C# compiler that ships with Windows. No SDK or Visual Studio is needed, which is also why the code sticks to C# 5 syntax.

| File | Contents |
| --- | --- |
| `src/AudioEngine.cs` | Finds audio sessions on every output device and applies volume, mute and pan |
| `src/CoreAudio.cs` | Windows Core Audio declarations |
| `src/AppIdentity.cs` | Works out a readable app name for each session |
| `src/ChannelStrip.cs`, `src/Controls.cs` | The channel layout, fader, knob and meter |
| `src/Program.cs`, `src/Theme.xaml` | Window, saved settings and styling |
