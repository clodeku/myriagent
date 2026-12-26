#!/bin/bash
# 建置 Mac 的原生外殼 libmacshell.dylib（在 Mac 上執行；要 Xcode 或 Command Line Tools）。
# 用法：tools/mac/build-native.sh <輸出資料夾> [原始碼資料夾；預設是 repo 裡的 src/*.Mac/Native] [快取資料夾]
# 有給快取資料夾時，原始碼和這支腳本都沒變就用上次建的（只留最近一份）。
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
native="${2:-$(ls -d "$here"/../../src/*.Mac/Native 2>/dev/null | head -1)}"
out="${1:?輸出資料夾}"
mkdir -p "$out"
cache=""
if [ -n "${3:-}" ]; then
  cache="$3/$(cat "$native"/* "$0" | shasum -a 256 | cut -c1-16)"
  if [ -f "$cache/libmacshell.dylib" ]; then
    cp "$cache/libmacshell.dylib" "$out/"
    exit 0
  fi
fi
# 優先用 Xcode 自帶的 SDK：命令列工具的 SDK 可能比連結器新（unknown architecture arm64e.x1）
sdk="/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk"
[ -d "$sdk" ] || sdk="$(xcrun --sdk macosx --show-sdk-path)"
xcrun clang -isysroot "$sdk" -mmacosx-version-min=14.0 -arch arm64 -dynamiclib -O2 -fobjc-arc \
  -Wall -Wno-deprecated-declarations -Werror=implicit-function-declaration -Werror=objc-method-access \
  -install_name @rpath/libmacshell.dylib \
  -framework Cocoa -framework WebKit -framework UserNotifications -framework Carbon -framework AVFoundation -framework AudioToolbox -framework CoreAudio \
  -framework IOKit -framework ImageIO -framework QuickLookThumbnailing -framework UniformTypeIdentifiers -framework ScreenCaptureKit -framework CoreMedia -framework CoreVideo \
  "$native"/*.m -o "$out/libmacshell.dylib"
echo "built $out/libmacshell.dylib"
if [ -n "$cache" ]; then
  rm -rf "$3"
  mkdir -p "$cache"
  cp "$out/libmacshell.dylib" "$cache/"
fi
