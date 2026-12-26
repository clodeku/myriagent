#!/bin/bash
# 準備 Mac 版的程式碼簽章身分：自己簽的憑證，放在獨立的鑰匙圈（不進使用者的登入鑰匙圈、不改系統的信任設定）。已經有就沿用。
# 用途只有一個：每一版的簽章身分都一樣，使用者允許過的麥克風、螢幕錄製、輔助使用換版後不必重新允許
# （沒有固定身分的臨時簽章，每一版對系統來說都是另一個程式）。它不是 Apple 的開發者憑證，第一次打開從網站下載的 app 仍要使用者自己允許。
# 更新包的真偽另外由發佈金鑰的簽章決定（docs/release.md），不靠這張憑證。
# 用法：signing-identity.sh <資料夾>    印出 KEYCHAIN=… 與 IDENTITY=…（憑證的 SHA-1）
set -euo pipefail
mkdir -p "${1:?資料夾}"
# 一定要絕對路徑：security 把相對路徑當成 ~/Library/Keychains 底下的
dir="$(cd "$1" && pwd)"
chmod 700 "$dir"
keychain="$dir/signing.keychain-db"
secret="$dir/keychain-password"
if [ ! -f "$keychain" ]; then
  umask 077
  work="$(mktemp -d "$dir/new.XXXXXX")"
  trap 'rm -rf "$work"' EXIT
  /usr/bin/openssl rand -hex 24 > "$secret"
  cat > "$work/cert.cnf" <<CNF
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = Myriagent Mac Signing
[ext]
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature
extendedKeyUsage = critical,codeSigning
CNF
  /usr/bin/openssl req -x509 -newkey rsa:3072 -nodes -days 7300 -config "$work/cert.cnf" -keyout "$work/key.pem" -out "$work/cert.pem" 2>/dev/null
  /usr/bin/openssl pkcs12 -export -inkey "$work/key.pem" -in "$work/cert.pem" -out "$work/id.p12" -passout "file:$secret" -name "Myriagent Mac Signing"
  security create-keychain -p "$(cat "$secret")" "$keychain"
  security unlock-keychain -p "$(cat "$secret")" "$keychain"
  security import "$work/id.p12" -k "$keychain" -P "$(cat "$secret")" -T /usr/bin/codesign >/dev/null
  security set-key-partition-list -S apple-tool:,apple: -s -k "$(cat "$secret")" "$keychain" >/dev/null
fi
security unlock-keychain -p "$(cat "$secret")" "$keychain"
security set-keychain-settings "$keychain"
identity="$(security find-certificate -c "Myriagent Mac Signing" -Z "$keychain" | awk '/SHA-1 hash:/ {print $3; exit}')"
[ -n "$identity" ] || { echo "找不到簽章憑證（$keychain）" >&2; exit 1; }
echo "KEYCHAIN=$keychain"
echo "IDENTITY=$identity"
