#!/bin/bash
# 在 Mac 上簽 Hub 的程式（由 tools/release/New-HubPackage.ps1 經 ssh 執行）。用法：sign-hub.sh <發佈資料夾> <簽章資料夾>
# Apple 晶片不執行沒有簽章的程式；用和 app 同一把自製的簽章，每一版的身分都一樣（防火牆認得是同一個程式）
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
folder="$(cd "$1" && pwd)"
identity="$(bash "$here/signing-identity.sh" "$2")"
KEYCHAIN="$(sed -n 's/^KEYCHAIN=//p' <<<"$identity")"
IDENTITY="$(sed -n 's/^IDENTITY=//p' <<<"$identity")"
xattr -cr "$folder"
chmod -R u=rwX,go=rX "$folder"
chmod 755 "$folder/MyriagentHub" "$folder/MyriagentHubUpdater"
sign() { codesign --force --timestamp=none --keychain "$KEYCHAIN" --sign "$IDENTITY" "$@" 2>&1 | grep -v "replacing existing signature" || true; }
find "$folder" -type f \( -name '*.dylib' -o -name createdump \) -print0 | while IFS= read -r -d '' file; do sign "$file"; codesign --verify --strict "$file"; done
sign --identifier app.myriagent.hub "$folder/MyriagentHub"
sign --identifier app.myriagent.hub.updater "$folder/MyriagentHubUpdater"
codesign --verify --strict "$folder/MyriagentHub"
codesign --verify --strict "$folder/MyriagentHubUpdater"
