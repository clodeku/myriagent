#!/bin/bash
# 在 Mac 上把 dotnet publish 的輸出組成 app 包、簽章、做成磁碟映像（由 tools/mac/Build-MacApp.ps1 經 ssh 執行）。
# 用法：package.sh <工作資料夾> <app 名稱> <bundle id> <版本 1.2.3> <release；開發版給 dev> <簽章資料夾>
#   工作資料夾裡要有：publish/（osx-arm64 自帶 .NET 的發佈）、native/（*.m、*.h）、resources/（AppIcon.icns、tray.png）、build-native.sh
#   產出：<工作資料夾>/out/<app 名稱>.app、<app 名稱>.dmg
set -euo pipefail
work="$(cd "${1:?工作資料夾}" && pwd)"; name="${2:?app 名稱}"; id="${3:?bundle id}"; version="${4:?版本}"; release="${5:?release}"; signing="${6:?簽章資料夾}"
here="$(cd "$(dirname "$0")" && pwd)"

exe="$(cd "$work/publish" && ls *.runtimeconfig.json | head -1)"; exe="${exe%.runtimeconfig.json}"
app="$work/out/$name.app"
rm -rf "$work/out"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources/app" "$app/Contents/Resources/bin"

cp -R "$work/publish/." "$app/Contents/Resources/app/"
bash "$here/build-native.sh" "$app/Contents/Resources/app" "$work/native" "$signing/native-cache"
mv "$app/Contents/Resources/app/$exe" "$app/Contents/MacOS/$exe"
cp "$work/resources/AppIcon.icns" "$work/resources/tray.png" "$app/Contents/Resources/"
[ "$release" = dev ] || printf '%s' "$release" > "$app/Contents/Resources/release.txt"

# Contents/MacOS 底下只能放程式（組件放在那裡簽章不合格）：執行檔裡記的組件位置改成 ../Resources/app/…（那個欄位有 1024 位元組，其餘是 0）
EXE="$exe" /usr/bin/perl -0777 -i -pe '
  BEGIN { $n = "$ENV{EXE}.dll"; $t = "../Resources/app/$n"; $z = length($t) - length($n) + 8; }
  $count = s/\Q$n\E(\0{$z})/$t . ("\0" x 8)/ge;
  die "執行檔裡找不到組件的名稱（$count）" unless $count == 1;' "$app/Contents/MacOS/$exe"

# 給對話裡的代理用的命令列工具：轉呼叫 app 的執行檔
for tool in remote schedule; do
  case "$exe" in Myriagent) prefix=myriagent ;; *) prefix="$(printf '%s' "$exe" | tr '[:upper:]' '[:lower:]')" ;; esac
  printf '#!/bin/sh\nexec "$(dirname "$0")/../../MacOS/%s" --%s-%s "$@"\n' "$exe" "$prefix" "$tool" > "$app/Contents/Resources/bin/$prefix-$tool"
done
chmod 755 "$app/Contents/MacOS/$exe" "$app/Contents/Resources/bin/"*

# 系統問使用者「要不要允許」時顯示的說明。代理的指令（終端機裡的程式）用到的權限也算在 app 頭上，所以列得比 app 自己用的多；沒寫說明的一律被系統直接拒絕
usage() { printf '  <key>%s</key><string>%s</string>\n' "$1" "$2"; }
{
  cat <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>$name</string>
  <key>CFBundleDisplayName</key><string>$name</string>
  <key>CFBundleIdentifier</key><string>$id</string>
  <key>CFBundleExecutable</key><string>$exe</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleDevelopmentRegion</key><string>zh-Hant</string>
  <key>CFBundleLocalizations</key><array><string>zh-Hant</string><string>en</string></array>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.developer-tools</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSSupportsAutomaticTermination</key><false/>
  <key>NSSupportsSuddenTermination</key><false/>
  <key>NSAppTransportSecurity</key><dict><key>NSAllowsArbitraryLoadsInWebContent</key><true/><key>NSAllowsLocalNetworking</key><true/></dict>
PLIST
  usage NSMicrophoneUsageDescription "錄下語音訊息，交給你選的 AI 代理"
  usage NSSpeechRecognitionUsageDescription "代理執行的工具要使用語音辨識"
  usage NSCameraUsageDescription "代理執行的工具要使用相機"
  usage NSAppleEventsUsageDescription "代理執行的指令要操作其他 app"
  usage NSDesktopFolderUsageDescription "代理要讀寫你在對話裡指定的桌面檔案"
  usage NSDocumentsFolderUsageDescription "代理要讀寫你在對話裡指定的文件"
  usage NSDownloadsFolderUsageDescription "代理要讀寫你在對話裡指定的下載項目"
  usage NSRemovableVolumesUsageDescription "代理要讀寫外接磁碟上的工作資料夾"
  usage NSNetworkVolumesUsageDescription "代理要讀寫網路磁碟上的工作資料夾"
  usage NSLocalNetworkUsageDescription "代理要連到區域網路上的電腦或開發伺服器"
  usage NSContactsUsageDescription "代理執行的指令要讀取聯絡資訊"
  usage NSCalendarsFullAccessUsageDescription "代理執行的指令要讀寫行事曆"
  usage NSRemindersFullAccessUsageDescription "代理執行的指令要讀寫提醒事項"
  usage NSPhotoLibraryUsageDescription "代理執行的指令要讀取照片"
  usage NSBluetoothAlwaysUsageDescription "代理執行的指令要使用藍牙"
  echo '</dict></plist>'
} > "$app/Contents/Info.plist"
plutil -lint -s "$app/Contents/Info.plist"
printf 'APPL????' > "$app/Contents/PkgInfo"

# 由裡往外簽：包裡的每個 Mach-O，最後是 app 包本身（涵蓋其他所有檔）
identity="$(bash "$here/signing-identity.sh" "$signing")"
KEYCHAIN="$(sed -n 's/^KEYCHAIN=//p' <<<"$identity")"
IDENTITY="$(sed -n 's/^IDENTITY=//p' <<<"$identity")"
sign() { codesign --force --timestamp=none --keychain "$KEYCHAIN" --sign "$IDENTITY" "$@" 2>&1 | grep -v "replacing existing signature" || true; }
find "$app/Contents/Resources/app" -type f \( -name '*.dylib' -o -name createdump \) -print0 | while IFS= read -r -d '' file; do sign "$file"; done
sign --identifier "$id" "$app"
codesign --verify --deep --strict "$app"
xattr -cr "$app"

# 磁碟映像：app 與「應用程式」的捷徑，拖過去就裝好
stage="$work/out/dmg"
mkdir "$stage"
cp -Rc "$app" "$stage/"
ln -s /Applications "$stage/Applications"
hdiutil create -quiet -volname "$name" -srcfolder "$stage" -fs HFS+ -format ULFO -ov "$work/out/$name.dmg"
rm -rf "$stage"
codesign --force --timestamp=none --keychain "$KEYCHAIN" --sign "$IDENTITY" "$work/out/$name.dmg"
echo "app=$app"
du -sh "$app" "$work/out/$name.dmg"
