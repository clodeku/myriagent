#!/bin/bash
# 在 Mac 上做 Hub 的安裝程式與磁碟映像（由 tools/hub-setup/New-HubSetup.ps1 經 ssh 執行）。
# 用法：package-hub-setup.sh <工作資料夾> <版本 1.2.3> <簽章資料夾> [--snapshot]
#   工作資料夾裡要有：main.m、AppIcon.icns、signing-identity.sh、package/（簽好的 Hub 套件：zip、manifest.json、manifest.sig）
#   產出：<工作資料夾>/out/MyriagentHub-Mac.dmg；--snapshot 另把視窗的幾個狀態畫成 out/shots/*.png
set -euo pipefail
work="$(cd "${1:?工作資料夾}" && pwd)"; version="${2:?版本}"; signing="${3:?簽章資料夾}"
name="Install Myriagent Hub"; exe=MyriagentHubSetup; id=app.myriagent.hub.setup
app="$work/out/$name.app"
rm -rf "$work/out"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources/package"
cp "$work"/package/* "$app/Contents/Resources/package/"
cp "$work/AppIcon.icns" "$app/Contents/Resources/"

sha="$(shasum -a 256 < "$(ls "$work"/package/*.zip)" | cut -c1-64)"
build() { xcrun clang -isysroot "$(xcrun --sdk macosx --show-sdk-path)" -mmacosx-version-min=14.0 -arch arm64 -O2 -fobjc-arc -Wall -Werror -framework Cocoa "-DPACKAGE_SHA256=$sha" "$@" "$work/main.m"; }
build -o "$app/Contents/MacOS/$exe"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>$name</string>
  <key>CFBundleDisplayName</key><string>安裝 Myriagent Hub</string>
  <key>CFBundleIdentifier</key><string>$id</string>
  <key>CFBundleExecutable</key><string>$exe</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleDevelopmentRegion</key><string>zh-Hant</string>
  <key>CFBundleLocalizations</key><array><string>zh-Hant</string></array>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
plutil -lint -s "$app/Contents/Info.plist"
printf 'APPL????' > "$app/Contents/PkgInfo"
chmod -R u=rwX,go=rX "$app"
xattr -cr "$app"

identity="$(bash "$work/signing-identity.sh" "$signing")"
KEYCHAIN="$(sed -n 's/^KEYCHAIN=//p' <<<"$identity")"
IDENTITY="$(sed -n 's/^IDENTITY=//p' <<<"$identity")"
codesign --force --timestamp=none --keychain "$KEYCHAIN" --sign "$IDENTITY" --identifier "$id" "$app"
codesign --verify --deep --strict "$app"

if [ "${4:-}" = --snapshot ]; then
  mkdir -p "$work/out/shots"
  shot="$work/out/shot.app"
  cp -Rc "$app" "$shot"
  build -DSNAPSHOT -o "$shot/Contents/MacOS/$exe"
  codesign --force --sign - "$shot"
  # 有人登入時在那個使用者的工作階段畫（ssh 的工作階段連不到視窗伺服器）；視窗不會顯示出來
  user="$(stat -f %Su /dev/console)"
  chmod 777 "$work/out/shots"
  if [ "$(id -u)" = 0 ] && [ "$user" != root ]; then
    share="$(mktemp -d /private/tmp/hub-shots.XXXXXX)"
    cp -R "$shot" "$share/"; mkdir "$share/out"; chmod -R 777 "$share"
    launchctl asuser "$(id -u "$user")" sudo -u "$user" "$share/shot.app/Contents/MacOS/$exe" --snapshot "$share/out"
    cp "$share"/out/*.png "$work/out/shots/"; rm -rf "$share"
  else
    "$shot/Contents/MacOS/$exe" --snapshot "$work/out/shots"
  fi
  rm -rf "$shot"
fi

stage="$work/out/dmg"
mkdir "$stage"
cp -Rc "$app" "$stage/"
hdiutil create -quiet -volname "Myriagent Hub" -srcfolder "$stage" -fs HFS+ -format ULFO -ov "$work/out/MyriagentHub-Mac.dmg"
rm -rf "$stage"
codesign --force --timestamp=none --keychain "$KEYCHAIN" --sign "$IDENTITY" "$work/out/MyriagentHub-Mac.dmg"
du -sh "$work/out/MyriagentHub-Mac.dmg"
