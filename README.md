<p align="center"><img src="docs/logo.png" width="112" alt=""></p>
<h1 align="center">BikPods</h1>
<p align="center">AirPods on Windows, including switching back and forth with an iPhone.</p>

<p align="center">
  <picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/home-dark.png"><img src="docs/screenshots/home-light.png" width="360" alt="Home screen with battery levels, noise control and microphone settings"></picture>
  &nbsp;
  <picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/settings-dark.png"><img src="docs/screenshots/settings-light.png" width="360" alt="Windows settings page with the iPhone switching option turned on"></picture>
</p>

I wanted my AirPods to jump between my iPhone and my Windows laptop the way they do between Apple devices. Windows doesn't do that, so BikPods does.

It's a modified version of [WPods](https://github.com/FPNDev/wpods) 0.4.5 by fpndev. The AirPods controls, the microphone work and the Bluetooth service are theirs. The iPhone switching, the 3D popup, the new name and the icon are what I added in December 2026. The battery popup for AirPods that are already connected comes from a newer WPods version, by Yuri Gentili.

## Switching with an iPhone

Play something on the iPhone and the AirPods go there, and whatever was playing on the PC pauses. Press play on the PC and they come back. With videos and music that takes about half a second. Both devices stay connected the whole time.

It's off by default. Turn on **Switch between this PC and iPhone** on the Windows settings page. The AirPods reconnect once, then it works.

Things worth knowing:

- It won't take the AirPods away from a call on the iPhone.
- Short notification sounds on the PC don't trigger a switch.
- Games and other apps without media controls can't be paused. You won't hear them while the iPhone plays.
- If the iPhone stops taking over, put both AirPods in the case for ten seconds and take them out again.
- While this is on, your PC tells the AirPods it was made by Apple, because they only share themselves between Apple devices. Nothing else sees that, but it isn't something Apple supports.

## The popup

<img src="docs/screenshots/popup.gif" width="320" align="right" alt="The popup: the case opens and turns, then the AirPods come out and their battery levels appear below">

Open the case near your PC and a card slides up in the corner of the screen. The lid opens, the case turns, and you can connect from there. Once the AirPods are connected they come out of the case and you see how full each part is.

If they're already connected, opening the case just shows the battery for a few seconds. You can turn that off with **AirPods case popup** on the Windows settings page.

The 3D models are my own, drawn live with WebGL, so there's no Apple artwork in here. AirPods Max get a flat picture. If you've turned off animation effects in Windows, nothing moves.

It needs one connection first: BikPods can only recognise your AirPods nearby after they've been connected once.

<br clear="right">

## Everything else it does

What you get depends on your AirPods model.

**Everyday**
- Battery for the left bud, the right bud and the case, with a warning when it's low
- Connect and disconnect from the app or with a hotkey
- Audio pauses when you take a bud out

**Sound**
- Noise Cancellation, Transparency, Adaptive and Off
- Conversation awareness, and how far it turns your media down
- Personalized Volume
- Hearing Aid and Media Assist on AirPods Pro 2 and Pro 3, using the hearing test from your iPhone
- A low latency option for games

**Microphone**
- Sound stays in stereo while the mic is on (AirPods 4, AirPods 5, Pro 2, Pro 3 and Max 2)
- Three mic modes with noise removal that runs on your own PC
- Voice enhancement for calls
- Choose which bud's mic to use
- An experimental HD voice mode for older AirPods

**Control**
- Press speed, press-and-hold behaviour and chime volume
- Hotkeys that work in any app. <kbd>Win</kbd>+<kbd>Alt</kbd>+<kbd>N</kbd> changes noise control and <kbd>Win</kbd>+<kbd>Alt</kbd>+<kbd>V</kbd> changes the mic mode
- A mixer for hearing your own mic, or another sound device, in your AirPods
- Heart rate on AirPods Pro 3 (not a medical device)
- Light and dark themes, and dozens of languages

## Before you install it

Please read this part.

BikPods takes over your PC's Bluetooth adapter and hands it back to Windows as a virtual one, using [usbip-win2](https://github.com/vadimgrn/usbip-win2). That's how it gets at features Windows doesn't offer. Your other Bluetooth devices should keep working, and uninstalling gives the adapter back.

I've only run it on my own laptop: Windows 11, an Intel adapter (USB ID 8087:0026) and AirPods Pro 2 with USB-C. Other adapters may behave differently, and WPods has open reports of Bluetooth going missing after a restart on some PCs. Make a restore point first. If Bluetooth disappears, uninstall BikPods and restart.

You can't have WPods and BikPods installed together, since both want the same adapter. Setup checks for that.

## Building it

There's no ready-made installer here yet, so you build your own. You need Windows 10 (2004 or later) or 11, 64-bit, and:

- .NET 10 SDK and Node.js
- Python 3.11
- Visual Studio with the C++ x64 tools and a Windows SDK (26100 or later)
- MSYS2 in `C:\msys64`
- Inno Setup 6

Then, from a folder with a plain English path that isn't inside OneDrive:

```powershell
.\build.ps1
```

The first run downloads and compiles FFmpeg, WebRTC and DeepFilterNet, and installs Rust if you don't have it, so give it half an hour. You'll find the result in `dist\BikPods-Setup.exe`. It isn't signed, so Windows will warn you about it.

To run the tests:

```powershell
dotnet test tests\WPods.Tests
```

Some of them replay messages recorded from real AirPods, with the addresses changed.

The code still says `WPods` in most places. That's on purpose, so fixes from WPods stay easy to merge. Automatic updates are off for the same kind of reason: they would install WPods over this.

## When something goes wrong

The logs are in `C:\ProgramData\BikPods\logs` and `%LOCALAPPDATA%\BikPods\logs`. They contain the names and Bluetooth addresses of your devices, so have a look before you post them anywhere.

If the problem is in the iPhone switching, open an issue here. If it also happens in WPods, it's better reported there.

## Thanks

- **fpndev** for [WPods](https://github.com/FPNDev/wpods), which nearly all of this is built on. If BikPods is useful to you, [support WPods](https://github.com/FPNDev/wpods#support-wpods).
- **[LibrePods](https://github.com/kavishdevar/librepods)** for working out how AirPods share themselves between devices.
- **Vadym Hrynchyshyn** for usbip-win2.

## License

GPL-3.0, same as WPods. Copyright (C) 2026 fpndev, with changes by Bikrant, 2026. See [LICENSE](LICENSE), and [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for everything else that's included.

BikPods comes with no warranty. It isn't made, endorsed or supported by Apple. AirPods, iPhone and the feature names belong to Apple Inc.
