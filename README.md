# FastVideo OMT Player for macOS

Also available as a **[Windows version](https://github.com/peteraellig/OMT-NDI-Player)**.

**Version 1.1.0.10** &middot; Apple silicon &middot; macOS 14 or later

A player for **Open Media Transport (OMT)** and **NDI** sources: picture, sound with level meters, fullscreen, optional HTTP API.

![FastVideo OMT Player for macOS playing a fireplace video from an OMT source with audio level meters](screenshot.png)

- macOS 14 or later, Apple silicon. Drag the app from the disk image to *Applications*.
- At the first start macOS asks whether the player may find devices on the local network: **Allow** (otherwise no sources are found).
- NDI sources need the NDI runtime, which comes with the free [NDI Tools](https://ndi.video/tools/). Without it the window says "NDI not installed"; OMT works.

## Use

1. Start an OMT or NDI output on the sender, for example vMix.
2. Choose the source and click **Connect**. An address such as `omt://192.168.1.20:6400` can be typed.
3. Choose the stereo pair or single channel to listen to. The sound follows the default device of the Mac.

Keys: **N** next source, **P** previous, **F** or a double-click fullscreen, **Esc** back to the window.

A source that disappears is shown as NO SIGNAL; the last picture stays, and it plays on by itself when the source is back.
**Settings**: automatic connection and fullscreen at the start (by name or number), HTTP API, receive quality.
**Help** in the window describes the HTTP API (`http://<player-mac>:25901/api/?Function=next`).

Fullscreen is on the monitor where the window is. With one monitor another program can be brought in front of it (Cmd-Tab); with several monitors the picture stays in front.
For smooth motion set the monitor to the frame rate of the source (50 Hz for 50p / 50i) in the system settings.

Settings and logs: `~/Library/Application Support/FastVideo OMT Player` (`omtplay.log`, `video-stats.log`).

## Build

.NET SDK 10 and the Xcode command line tools.

```sh
./build-dev.sh                                   # bin/run/fastvideo-omt-player
bin/run/fastvideo-omt-player --test              # tests without window and source
./build-app.sh                                   # dist/FastVideo OMT Player.app
```

## License

[MIT License](LICENSE), Copyright (c) 2026 Peter Aellig / Nicos Manadis. Third-party components: [mac/THIRD-PARTY-NOTICES.txt](mac/THIRD-PARTY-NOTICES.txt).
