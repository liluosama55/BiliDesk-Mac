# BiliDesk native playback helper

Standalone macOS AppKit/AVKit player; macOS 13+, H.264/AAC recommended. No external runtime dependencies. The app's loopback proxy converts indexed DASH to HLS. For Bilibili HDR (`qn=125`) it combines each requested video/audio fragment without transcoding, using one AVPlayer timeline. Other streams can use direct composition or, when eligible, full preloading as a fallback; the indexed HDR route does not fall back to full preloading. Closing normally cleans temporary files; forced termination can leave BiliDeskPlayer-prefixed temporary directories.

## Build and launch

From the workspace root:

```sh
bash native/build.sh
native/build/BiliDeskPlayer /absolute/path/playback.json
```

The script invokes `xcrun swiftc -swift-version 5 -O -target arm64-apple-macosx13.0 -framework AppKit -framework AVKit -framework AVFoundation native/main.swift -o native/build/BiliDeskPlayer` on Apple Silicon. Set `ARCH=x86_64` for an Intel build. It requires Apple's Swift compiler/Command Line Tools, not ffmpeg. The compiled helper uses system frameworks and Swift runtime.

## Descriptor interface

UTF-8 JSON, case-sensitive camelCase keys:

```json
{
  "title": "BiliDesk playback",
  "videoUrl": "https://cdn.example/video.m4s",
  "audioUrl": "https://cdn.example/audio.m4s",
  "referer": "https://www.bilibili.com/",
  "userAgent": "Mozilla/5.0"
}
```

| Field | Required | Behavior |
|---|---|---|
| videoUrl | Yes | HTTP(S), file URL, or local path |
| audioUrl | No | Separate audio track; omit for muxed MP4 |
| title | No | Window title |
| referer | No | HTTP Referer on both media requests |
| userAgent | No | HTTP User-Agent on both media requests |

Relative local paths resolve against the descriptor directory. The descriptor must remain available until the process has read it. URLs and header values are not printed. Error messages go to the window and stderr. Closing the player terminates its process. Launch with an argument-list API (`ProcessStartInfo.ArgumentList`), not shell interpolation. Bundle the executable beside the C# application's resources and preserve its executable permission. Each invocation owns one window/process.

The C# selector should prefer video `codecid=7` (H.264) and AAC audio. DASH composition preserves track presentation offsets. One AVPlayer owns the combined timeline, so built-in scrubbing, playback rate, pause, and seeks affect both streams together. The helper does not rely on drift correction between two independent players. Muxed remote MP4 uses AVURLAsset with `AVURLAssetHTTPHeaderFieldsKey`; this practical but non-publicly documented option was tested against the local header-enforcing HTTP Range server. Actual CDN redirects, token expiry and production Bilibili delivery remain integration tests, not claimed results.

## Controls

Floating AVKit controls provide scrubbing and playback controls. Space toggles pause, Left/Right seek five seconds, Up/Down adjust volume, F toggles fullscreen, Escape exits fullscreen, and Command-Q quits. Loading and errors appear above the video.

## Verify playback

```sh
native/build/BiliDeskPlayer --self-test /absolute/path/synthetic.mp4
native/build/BiliDeskPlayer --self-test /absolute/path/playback.json
```

Self-test runs without a visible window, requires at least one video and one audio track, decodes an actual video pixel buffer, and waits for at least 0.75 seconds of advancing playback time. It prints one JSON status line and exits 0 on success or 1 on failure (60-second timeout, including download). This validates tracks, video decoding and playback progress, **not physical speaker output or perceptual lip sync**; `audioOutputVerified` is explicitly false. Use media longer than two seconds. Set `BILIDESK_TEST_PROGRESS=8` to make the test run across several media fragments; with `resumeSeconds` in the descriptor, check `positionSeconds` in the output to confirm the requested position. Normal GUI loading is not subject to the self-test timeout.

Reproduce the development tests (ffmpeg and Python 3 are test-only dependencies):

```sh
ffmpeg -hide_banner -loglevel error -f lavfi -i testsrc2=size=320x180:rate=24 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 4 -c:v libx264 -pix_fmt yuv420p -c:a aac -movflags +faststart -y native/build/self-test.mp4
native/build/BiliDeskPlayer --self-test native/build/self-test.mp4
python3 native/test_http.py native/build/self-test.mp4
```

The HTTP test creates fragmented independent video/audio MP4s and a localhost server enforcing both headers, tests muxed range playback and split composition, and records JSON evidence in [http-test-results.json](build/http-test-results.json). Local muxed MP4, HTTP muxed Range playback, and HTTP separate fragmented tracks all passed on this Apple Silicon host. The split download sends ordinary full GETs to range-capable media endpoints; it is not a progressive DASH player. No production CDN test or interactive visual review has been performed.
