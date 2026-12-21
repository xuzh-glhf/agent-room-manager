#!/bin/bash
# Build Agent Room 管理器 (RoomManager.app) with the CommandLineTools toolchain.
# Usage: ./build.sh [output.app]     default: ~/Applications/RoomManager.app
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
OUT="${1:-$HOME/Applications/RoomManager.app}"
export DEVELOPER_DIR=/Library/Developer/CommandLineTools
SDK="$DEVELOPER_DIR/SDKs/MacOSX.sdk"
BUILD="$ROOT/.build"
mkdir -p "$BUILD"

# SwiftUI's @State / @Observable etc. are macros in the current SDK; the CommandLineTools
# toolchain does not ship libSwiftUIMacros.dylib, so load it from the Xcode platform dir.
PLUGIN_PATH="/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/usr/lib/swift/host/plugins"
EXTRA=()
if [ -d "$PLUGIN_PATH" ]; then EXTRA+=(-plugin-path "$PLUGIN_PATH"); fi

/usr/bin/xcrun swiftc -sdk "$SDK" -target arm64-apple-macos13.0 -swift-version 5 -O \
  -parse-as-library "${EXTRA[@]}" -o "$BUILD/RoomManager" \
  "$ROOT/Sources/RoomCore.swift" "$ROOT/Sources/RoomManagerApp.swift"

rm -rf "$OUT"
mkdir -p "$OUT/Contents/MacOS" "$OUT/Contents/Resources"
cp "$BUILD/RoomManager" "$OUT/Contents/MacOS/RoomManager"
cp "$ROOT/Resources/Info.plist" "$OUT/Contents/Info.plist"
if [ -f "$ROOT/Resources/AppIcon.icns" ]; then
  cp "$ROOT/Resources/AppIcon.icns" "$OUT/Contents/Resources/AppIcon.icns"
fi
printf 'APPL????' > "$OUT/Contents/PkgInfo"
/usr/bin/codesign --force --sign - "$OUT" >/dev/null 2>&1 || /usr/bin/codesign --force --sign - "$OUT"
echo "built: $OUT"
