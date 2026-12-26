#!/bin/bash
# 在 Mac 上執行測試程式（由 Test-Mac.ps1 送過來）。用法：run-tests.sh <工作資料夾> <測試程式的名稱> [篩選的類別]
# 以主控台登入的使用者執行，家目錄、安裝位置都在工作資料夾裡：不碰使用者真的資料。
set -euo pipefail
work="$1"; name="$2"; filter="${3:-}"
user="$(stat -f %Su /dev/console)"
[ "$user" != root ] || user="$(id -un)"
mkdir -p "$work/home/Library/Application Support" "$work/install"
bash "$work/build-native.sh" "$work/tests" "$work/Native" "$HOME/myriagent-mac-build/signing/native-cache"
chmod +x "$work/tests/$name"
chown -R "$user" "$work"
cd "$work"
args=(-noLogo -noColor)
[ -z "$filter" ] || args+=(-class "$filter")
# 進到那個使用者的登入環境（launchd 的使用者網域）：launchctl 這類指令和 app 看到的一樣
as=()
[ "$(id -u)" != 0 ] || as=(launchctl asuser "$(id -u "$user")" sudo -u "$user")
"${as[@]}" env -i HOME="$work/home" CFFIXED_USER_HOME="$work/home" USER="$user" LOGNAME="$user" TMPDIR=/private/tmp PATH=/usr/bin:/bin:/usr/sbin:/sbin LANG=zh_TW.UTF-8 \
  MYRIAGENT_UPDATE_E2E=1 MYRIAGENT_UPDATE_E2E_ROOT="$work/install" "$work/tests/$name" "${args[@]}" &
running=$!
# 正常約 10 秒：滿 90 秒就是卡住，留下每條執行緒停在哪裡再結束
( sleep 90; pid="$(pgrep -f "^$work/tests/$name" | head -1)"; echo "卡住了（90 秒）："; sample "$pid" 1 2>/dev/null | grep -E 'Thread_|SystemNative_' | head -60; pkill -9 -f "^$work/tests/$name" ) &
watchdog=$!
disown "$watchdog"
code=0
wait "$running" || code=$?
pkill -P "$watchdog" 2>/dev/null || true
kill "$watchdog" 2>/dev/null || true
exit "$code"
