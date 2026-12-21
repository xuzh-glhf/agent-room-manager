#!/bin/bash
# Run the RoomCore test harness against a throwaway /tmp room root (never touches the real rooms).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")" && pwd)"
export DEVELOPER_DIR=/Library/Developer/CommandLineTools
SDK="$DEVELOPER_DIR/SDKs/MacOSX.sdk"
TMP="/tmp/room-manager-test-$$"
trap 'rm -rf "$TMP"' EXIT
mkdir -p "$TMP/rooms" "$ROOT/.build"
/usr/bin/xcrun swiftc -sdk "$SDK" -target arm64-apple-macos13.0 -swift-version 5 -O \
  -o "$ROOT/.build/RoomCoreTests" "$ROOT/Sources/RoomCore.swift" "$ROOT/Tests/main.swift"
ROOM_MANAGER_ROOMS_ROOT="$TMP/rooms" \
ROOM_MANAGER_DEFAULT_HOME="$TMP/main" \
ROOM_MANAGER_CLI="${ROOM_MANAGER_CLI:-$HOME/.agentpet/room/room}" \
  "$ROOT/.build/RoomCoreTests"
