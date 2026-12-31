# FastVideo OMT Player for macOS

Also available as a **[Windows version](https://github.com/peteraellig/OMT-NDI-Player)**.

Discover and play live **Open Media Transport (OMT)** and **NDI** sources with multichannel audio meters, automatic reconnection and optional HTTP control. For local files and cue lists, use [FastVideo Media Player](https://github.com/peteraellig/fast-video-player-macos).

## Download

**[Download FastVideo OMT Player 1.1.0.10 for macOS (.dmg)](https://github.com/peteraellig/OMT-NDI-Player-macos/releases/download/v1.1.0.10/FastVideo-OMT-Player-1.1.0.10-macOS.dmg)**

Apple silicon &middot; macOS 14 or later &middot; [Release notes](https://github.com/peteraellig/OMT-NDI-Player-macos/releases/tag/v1.1.0.10) &middot; [SHA-256 checksum](https://github.com/peteraellig/OMT-NDI-Player-macos/releases/download/v1.1.0.10/FastVideo-OMT-Player-1.1.0.10-macOS.dmg.sha256)

![FastVideo OMT Player for macOS playing a fireplace video from an OMT source with audio level meters](screenshot.png)

## Installation

1. Open `FastVideo-OMT-Player-1.1.0.10-macOS.dmg` and drag **FastVideo OMT Player** to **Applications**.
2. Eject the disk image and launch the app from **Applications**. Allow local network access when macOS asks.
3. For NDI, install [NDI Tools](https://ndi.video/tools/) on the Mac. OMT works without it.

To check the download, save the DMG and its checksum in the same folder and run this command there in Terminal.

```sh
shasum -a 256 -c FastVideo-OMT-Player-1.1.0.10-macOS.dmg.sha256
```

## Features

- Discover OMT and NDI sources in one list and play video with audio.
- Switch sources with **N** (next) and **P** (previous), including in fullscreen.
- A source that disappears is shown as NO SIGNAL and comes back by itself; the last picture stays meanwhile.
- Sound follows the default audio device on the Mac.
- **F** or a double-click on the picture toggles fullscreen; **Esc** returns to the window.
- Listen to stereo pairs **1/2, 3/4, 5/6, 7/8**, or duplicate any single input channel **1-8** to both speakers.
- Vertical input audio meters show the received channel count, up to eight channels, independently of the listening selection.
- OMT video + audio receive rate in Mbit/s; NDI bandwidth displays **n/a** because the standard receive API does not expose network byte counters.
- Optional automatic connection and fullscreen at startup, by source name or by position in the list.
- Optional HTTP API with a configurable port and password.

## Getting started

1. Start an OMT or NDI output on the sender, for example in vMix.
2. Select the source and click **Connect**, or enter an address such as `omt://192.168.1.20:6400` and press Return.
3. Choose a stereo pair or a single channel to monitor.
4. Open **Settings** to configure startup, receive quality and the API.

Full screen uses the display containing the player window. For smooth motion, match the display refresh rate to the source, for example 50 Hz for 50p or 50i. Settings and logs are in `~/Library/Application Support/FastVideo OMT Player`.

### Receive quality

Settings take effect on the **next connection**: save, disconnect and reconnect.

| Setting | Choices | Behavior |
| --- | --- | --- |
| OMT quality preference | Default, Low, Medium, High | A request to the sender. A fixed sender quality takes precedence. With an automatic sender, the highest receiver preference wins. |
| NDI receive bandwidth | Highest, Lowest | Highest requests full resolution; Lowest requests reduced bandwidth and resolution. |

Defaults retain normal playback: OMT Default and NDI Highest. These settings do not select the sender's codec or turn an NDI High Bandwidth source into NDI HX.

## HTTP API

Enable **API enabled (network)** in Settings and click **Save**. The default port is **25901**. The API listens on all network interfaces while enabled. Settings changes apply immediately.

```text
http://127.0.0.1:25901/api/?Function=next
http://<player-mac-ip>:25901/api/?Function=next&Password=MyPassword
```

Use HTTP GET. Replace the IP address when calling from another device.

| Function | Action |
| --- | --- |
| `prev` | Select and connect the previous source; wrap around the list. |
| `next` | Select and connect the next source; wrap around the list. |
| `fullOn` | Enter fullscreen; requires a connected source. |
| `fullOFF` | Leave fullscreen. |
| `connect` | Connect the selected source; an already connected selection stays connected. |

Function names are case-insensitive. Repeating `fullOn` or `fullOFF` does not toggle the state. Source changes preserve fullscreen.

The optional password is case-sensitive. Use **Show** to reveal or edit it in Settings. An empty password disables password checking. Add it with **`&Password=`**, not a second `?`. URL-encode special characters in the password, for example `&` as `%26` and `+` as `%2B`. HTTP is unencrypted and query passwords can appear in browser history or request logs.

Responses: **200** OK, **400** unknown function, **401** incorrect/missing password, **409** no suitable source/connection, **500** execution error, **503** stopping/unavailable. An API Help window is also available in Settings.

## Build from source

Install the .NET 10 SDK and Xcode Command Line Tools.

```sh
./build-dev.sh
bin/run/fastvideo-omt-player --test
./build-app.sh --dmg
```

The test command runs without a window or live source. The packaging script writes the app and disk image to `dist/`.

## License

[MIT License](LICENSE), Copyright (c) 2026 Peter Aellig / Nicos Manadis. Third-party components: [mac/THIRD-PARTY-NOTICES.txt](mac/THIRD-PARTY-NOTICES.txt).
