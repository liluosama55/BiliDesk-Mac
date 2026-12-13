#!/bin/bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")" && pwd)"
ARCH="${ARCH:-$(uname -m)}"
mkdir -p "$ROOT/build"
xcrun swiftc -swift-version 5 -O -target "${ARCH}-apple-macosx13.0" \
  -framework AppKit -framework AVKit -framework AVFoundation -framework WebKit \
  -Xlinker -sectcreate -Xlinker __TEXT -Xlinker __info_plist -Xlinker "$ROOT/PlayerInfo.plist" \
  "$ROOT/main.swift" "$ROOT/DanmakuOverlay.swift" "$ROOT/SubtitleOverlay.swift" "$ROOT/DrawerPanel.swift" "$ROOT/WebLogin.swift" "$ROOT/VideoCache.swift" -o "$ROOT/build/BiliDeskPlayer"
