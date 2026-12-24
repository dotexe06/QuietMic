# QuietMic

A small Windows app that removes background noise, mouse clicks and distant voices from your microphone in real time.

Microphone -> DeepFilterNet (AI noise removal) -> voice gate -> voice changer -> bass / clarity / treble -> virtual microphone

## Features

- AI noise removal that runs on the processor, with adjustable strength
- **Ignore distant voices**: mutes anything quieter than a chosen level, set by hand or from your own voice
- **Voice changer**: 24 voices such as Deeper, Child, Whisper, Robot, Movie trailer and Old wizard, or your own pitch and voice size. Most voices add 25 ms of delay; Radio and Cave add none
- **Mute button and keyboard shortcuts** that also work in games: Ctrl+Alt+F8 mutes, F9 turns the voice on or off, F10 and F11 switch voices
- Bass, clarity and treble
- **Listen live**, and an 8-second before / after test
- Starts with Windows, hidden near the clock, and reconnects when the microphone comes back

## Download

1. Get the `setup.exe` file from the [latest release](https://github.com/dotexe06/QuietMic/releases/latest) and run it.
   It installs for you only and helps you get [VB-CABLE](https://vb-audio.com/Cable/), which other apps need to hear QuietMic.
2. Open QuietMic and click **Start**.
3. In Discord, OBS or your game, choose **CABLE Output (VB-Audio Virtual Cable)** as the microphone.

Needs 64-bit Windows 10 or 11. Windows may warn about an unknown publisher, because the app is not signed.
To remove QuietMic, use Windows Settings > Apps.

## Build it yourself

1. Install [VB-CABLE](https://vb-audio.com/Cable/) and restart the PC.
2. Download `deep_filter_ladspa-0.5.6-x86_64-pc-windows-msvc.dll` from the
   [DeepFilterNet 0.5.6 release](https://github.com/Rikorose/DeepFilterNet/releases/tag/v0.5.6).
   Put it in this folder and rename it to `deep_filter.dll`.
3. Build `QuietMic.exe`. It uses the C# compiler included in Windows, so nothing else is needed:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\build.ps1
   ```

4. Run `QuietMic.exe` and click **Start**.
5. In Discord, OBS or your game, choose **CABLE Output (VB-Audio Virtual Cable)** as the microphone.

If the AI model does not load, install the Microsoft Visual C++ x64 runtime.

To build the installer into the `release` folder, run `powershell -ExecutionPolicy Bypass -File .\installer\build-setup.ps1`.

## Good to know

- Minimise the window to keep it running near the clock. Closing the window quits the app.
- While you are talking, a distant voice can still be heard faintly behind you.
- Settings are saved in `settings.ini` next to the app.

## Credits

- [DeepFilterNet](https://github.com/Rikorose/DeepFilterNet) by Hendrik Schröter (MIT / Apache 2.0)
- [VB-CABLE](https://vb-audio.com/Cable/) by VB-Audio (donationware)
