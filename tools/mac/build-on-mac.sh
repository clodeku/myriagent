#!/bin/bash
# 直接在 Mac 上從原始碼建出 app（不經開發機、不必 ssh）：dotnet publish → package.sh。要 .NET 10 SDK 與 Xcode（或 Command Line Tools）、Apple 晶片。
# 用法：tools/mac/build-on-mac.sh [輸出資料夾；預設 out/mac]
#   環境變數：NAME（app 名稱）、BUNDLE_ID、VERSION（1.2.3）、EDITION（standalone＝單機版）、SIGNING（簽章資料夾；預設 ~/.myriagent-mac-signing，不要刪：
#   換一張憑證，使用者允許過的麥克風、螢幕錄製就要重新允許）
# 建出來的是開發版：不會自己更新。
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
out="${1:-$repo/out/mac}"
mkdir -p "$out"; out="$(cd "$out" && pwd)"
project="$(ls -d "$repo"/src/*.Mac | head -1)"
version="${VERSION:-0.0.1}"
command -v dotnet >/dev/null || { echo "找不到 dotnet：請先安裝 .NET 10 SDK（https://dotnet.microsoft.com/download）" >&2; exit 1; }

work="$out/work"
rm -rf "$work"; mkdir -p "$work"
dotnet publish "$project/$(basename "$project").csproj" -c Release -r osx-arm64 --self-contained true -o "$work/publish" -v quiet -p:Version="$version" ${EDITION:+-p:AppEdition="$EDITION"}
cp -R "$project/Native" "$work/native"
cp -R "$project/Resources" "$work/resources"
bash "$here/package.sh" "$work" "${NAME:-Clode Myriagent}" "${BUNDLE_ID:-app.myriagent}" "$version" dev "${SIGNING:-$HOME/.myriagent-mac-signing}"
rm -rf "$out/${NAME:-Clode Myriagent}.app"
mv "$work/out/"* "$out/"
rm -rf "$work"
echo "完成：$out"
