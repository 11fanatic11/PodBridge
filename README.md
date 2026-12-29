<div align="center">

<img src="docs/logo.png" width="96" alt="PodBridge logo">

# PodBridge

**Use your HomePods as speakers for your Windows PC.**

<a href="https://github.com/11fanatic11/PodBridge/releases/latest"><img src="https://img.shields.io/badge/Download-for%20Windows-2F6FEB?style=for-the-badge" alt="Download for Windows"></a>

Free for personal and commercial use · Windows 10 and 11 (64-bit) · Nothing else to install

<img src="docs/screenshot-dark.png" width="360" alt="PodBridge in dark mode">&nbsp;&nbsp;<img src="docs/screenshot-light.png" width="360" alt="PodBridge in light mode">

</div>

## What it does

PodBridge plays whatever your PC is playing on one or more HomePods on your network.

- **Several HomePods at once**, kept in time with each other.
- **Choose what each one plays:** the full mix, left, right, bass or treble. Two HomePods make a stereo pair, and a
  Bass speaker takes the low end off the others, like a subwoofer.
- **Play a console or another device** through your PC's line-in or microphone jack.
- **One volume for everything**, plus a slider for each HomePod.
- **Short delay:** 50 ms of buffering, plus whatever the HomePod itself adds.
- **Reconnects by itself** to the HomePods you left switched on, and can start with Windows.
- **Dark and light modes**, with a picture of each HomePod in its own colour.

## Install

1. Download `PodBridge-Setup-x.y.z.exe` from the [latest release](https://github.com/11fanatic11/PodBridge/releases/latest).
2. Run it. It installs for your user account only, so it needs no administrator password.
3. Windows may say **"Windows protected your PC"**, because the installer is not code-signed. Click **More info**, then
   **Run anyway**.
4. Open PodBridge and switch a HomePod on.

### Before your first song

- In the Home app, open **Home Settings > Speakers & TV > Allow Speaker & TV Access**, choose **Anyone on the Same
  Network** and leave the password off.
- Your PC and HomePods must be on the same network.
- If Windows Firewall asks about PodBridge, allow it. If a HomePod will not connect and PodBridge shows **Allow in
  Firewall**, click that. It adds one rule for PodBridge, limited to your local network, and asks for administrator
  approval.

## Using it

| Control | What it does |
| --- | --- |
| Switch on a HomePod | Start or stop playing on it |
| Its volume slider | Volume of that HomePod only |
| **All speakers** | Sets every connected HomePod to exactly that volume |
| **All** | The normal stereo mix (default) |
| **Left** / **Right** | One channel only |
| **Bass** | Only the lows, below about 250 Hz. While one is connected, All, Left and Right leave the bass to it |
| **Treble** | Only the highs, above about 2 kHz |
| Sun / moon button | Switch between dark and light |
| Right-click a picture | Change its colour, if PodBridge guessed wrong |
| **Source** | What to play: one of your PC's outputs, or an input such as a line-in jack |
| **Boost** | Shown for inputs only: turns up a quiet one |

Using only Bass and Treble speakers leaves out the middle of the music, so keep at least one on All, Left or Right.

Closing the window keeps PodBridge running in the system tray. To close it completely, press **Exit** at the top of
the window, or right-click the tray icon and choose **Quit**.

**Playing a console or another device.** Run a cable from its headphone or line output into your PC's line-in (or
microphone) jack, then choose that jack, listed as *Input: …*, as the **Source**. HomePods then play that device instead
of the PC's sound, slightly behind the picture. A line-in jack gives stereo; a microphone jack may only give mono.

**Want to hear only the HomePods?** PodBridge copies the sound Windows is playing, so your PC's own speakers carry on.
To silence them, install a virtual audio cable such as [VB-CABLE](https://vb-audio.com/Cable/), set Windows' output
to *CABLE Input*, and choose *CABLE Input* as the **Source** in PodBridge.

## Which HomePods work

Tested with **HomePod mini** and **HomePod (2nd generation)** on HomePod software 27.2.1. The first-generation HomePod
has not been tested. Speakers that are not HomePods are not listed, and neither is a HomePod that requires a password.

PodBridge is an unofficial app, so a future HomePod update could stop it working.

## Known issues

- **Popping with *Oculus Virtual Audio Device*.** If Windows' sound output is set to this device, which the Oculus
  (Meta Quest) software installs, the HomePods can make popping noises. Choose your headphones or speakers as the
  Windows output instead. Check it again after using VR.

## Troubleshooting

| Problem | What to try |
| --- | --- |
| No HomePods appear | Check they are powered, on the same network, and set to allow access without a password. Press the refresh button. |
| "did not answer SETUP" | Windows Firewall is blocking PodBridge. Use **Allow in Firewall**. |
| "refused pairing" | The HomePod's access setting is *Only People Sharing This Home*, or it has a password. |
| Popping although **Details** shows nothing | See [Known issues](#known-issues). |
| Crackling or dropouts | Open **Details** and look for re-sent packets. Move the router or HomePod, and use a wired connection for the PC. |

The **Details** section shows a live log. **Copy** puts it on the clipboard so you can attach it to an
[issue](https://github.com/11fanatic11/PodBridge/issues).

## Privacy

PodBridge has no accounts, analytics or ads. It talks to your HomePods over your own network. The only thing it fetches
from the internet is each HomePod's picture, from Apple's image server, which it then keeps in
`%APPDATA%\PodBridge\images`.

## Uninstall

Remove **PodBridge** from **Settings > Apps > Installed apps**. Your settings stay in `%APPDATA%\PodBridge`; delete that
folder too if you want them gone.

## Build from source

You need the .NET 8 SDK, plus [Inno Setup](https://jrsoftware.org/isdl.php) 6.3 or newer for the installer. To build
the app:

```powershell
dotnet publish App\PodBridge.csproj -c Release -o dist\PodBridge
```

To build the installer into `artifacts\`:

```powershell
.\installer\build.ps1
```

There is also a small diagnostic tool in `Cli\` (`podbridge-cli list | info | pair | test | stream`).

## How it works

AirPlay 2 realtime audio, written from scratch using only .NET's built-in libraries:

- mDNS discovery of `_airplay._tcp` (`Core/AirPlay/Discovery.cs`)
- HomeKit *transient* pairing (SRP-6a), then ChaCha20-Poly1305 encrypted RTSP (`Core/Protocol/`)
- Binary-plist `SETUP` with NTP timing, `RECORD`, volume and keep-alive (`Core/AirPlay/AirPlaySession.cs`)
- WASAPI loopback capture at 44.1 kHz stereo, sent as lossless ALAC in encrypted RTP with retransmission
  (`Core/Audio`, `Core/AirPlay/AlacEncoder.cs`)
- One shared media clock, so every speaker gets identical timestamps (`Core/AirPlay/StreamEngine.cs`)
- Linkwitz-Riley crossovers for Bass and Treble (`Core/Audio/SoundShaper.cs`)

## Licence and contact

Copyright © 2026 **Fanatic**. You may use PodBridge for personal or commercial purposes. Modifying or republishing it
needs written permission. See [LICENSE](LICENSE) for the exact terms.

Built with **Claude Sonnet 5.6**.

- Website: [fanaticdev.xyz](https://fanaticdev.xyz)
- Email: [fanatic@fanaticdev.xyz](mailto:fanatic@fanaticdev.xyz)

<sub>PodBridge is not affiliated with or endorsed by Apple. Apple, HomePod and AirPlay are trademarks of Apple Inc.
HomePod pictures belong to Apple.</sub>
