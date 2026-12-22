#!/bin/bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
ARCH="${ARCH:-arm64}"
case "$ARCH" in arm64) RID=osx-arm64 ;; x86_64) RID=osx-x64 ;; *) echo "ARCH must be arm64 or x86_64" >&2; exit 1 ;; esac
DOTNET="${DOTNET:-$ROOT/tooling/dotnet/dotnet}"
if [[ ! -x "$DOTNET" ]]; then DOTNET="$(command -v dotnet)"; fi
VERSION="1.2.5"
OUT="$ROOT/dist/$VERSION/$RID"
APP="$OUT/BiliDesk Mac.app"
PUBLISH="$ROOT/artifacts/publish/$RID"
mkdir -p "$ROOT/artifacts"
rm -rf "$PUBLISH"
"$DOTNET" publish src/BiliDesk.Mac/BiliDesk.Mac.csproj -c Release -r "$RID" --self-contained true -o "$PUBLISH" -p:MacBundleHostPath="$PUBLISH/BiliDeskMac" -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false
ARCH="$ARCH" bash native/build.sh
cp native/build/BiliDeskPlayer "$PUBLISH/BiliDeskPlayer"
for binary in "$PUBLISH/"*.dylib "$PUBLISH/BiliDeskMac" "$PUBLISH/BiliDeskPlayer"; do
    codesign --force --sign - "$binary"
done
# Keep managed assemblies in Resources, not the nested-code MacOS directory.
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
mv "$PUBLISH/BiliDeskMac" "$APP/Contents/MacOS/BiliDeskMac"
ditto "$PUBLISH" "$APP/Contents/Resources/bin"
cp src/BiliDesk.Core/LICENSE "$APP/Contents/Resources/LICENSE"
cp src/BiliDesk.Core/NOTICE "$APP/Contents/Resources/NOTICE"
cp packaging/Info.plist "$APP/Contents/Info.plist"
ICONSET="$ROOT/artifacts/AppIcon.iconset"
mkdir -p "$ICONSET"
for size in 16 32 128 256 512; do
    sips -z "$size" "$size" assets/app.png --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
    double=$((size * 2))
    sips -z "$double" "$double" assets/app.png --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
# Ad-hoc signing for local use; distribution notarization requires a Developer ID.
codesign --force --sign - "$APP"
codesign --verify --deep --strict "$APP"
plutil -lint "$APP/Contents/Info.plist"
echo "Built: $APP"
if [[ "${PACKAGE_DMG:-1}" == 1 ]]; then
    STAGE="$(mktemp -d "$ROOT/artifacts/dmg-stage.XXXXXX")"
    ditto "$APP" "$STAGE/BiliDesk Mac.app"
    ln -s /Applications "$STAGE/Applications"
    hdiutil create -volname "BiliDesk Mac" -srcfolder "$STAGE" -ov -format ULMO "$ROOT/dist/BiliDesk-Mac-$VERSION-$ARCH.dmg"
    rm -rf "$STAGE"
fi
