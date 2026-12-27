#!/bin/bash
# 在 Mac 上執行 Hub 的測試（由 Test-MacHub.ps1 送過來）。用法：run-hub-tests.sh <工作資料夾> [篩選]
# 以主控台登入的使用者執行，家目錄與暫存都在工作資料夾裡；測試分成幾個程序同時跑，失敗的那一組重跑一次。
set -uo pipefail
work="$1"; filter="${2:-}"
user="$(stat -f %Su /dev/console)"
[ "$user" != root ] || user="$(id -un)"
mkdir -p "$work/home" "$work/t"
chmod +x "$work/repo/run/hub-tests" "$work/repo/run/MyriagentHub"
xattr -cr "$work"
chown -R "$user" "$work"
as=()
[ "$(id -u)" != 0 ] || as=(sudo -u "$user")
clean=(env -i HOME="$work/home" USER="$user" TMPDIR="$work/t/" PATH=/usr/bin:/bin:/usr/sbin:/sbin LANG=zh_TW.UTF-8)

group() {
  local name="$1" log="$work/$1.log"
  "${as[@]}" "${clean[@]}" "$work/repo/run/hub-tests" "$2" > "$log" 2>&1 && { echo "$name：$(tail -1 "$log")"; return 0; }
  echo "$name 有失敗，重跑一次："
  grep -A 3 -E '^(失敗 |執行錯誤|卡住)' "$log" | cut -c1-1200 | head -40
  "${as[@]}" "${clean[@]}" "$work/repo/run/hub-tests" "$2" > "$log" 2>&1 && { echo "$name：$(tail -1 "$log")"; return 0; }
  cat "$log"
  return 1
}

n=MyriagentHub.Tests
code=0
if [ -n "$filter" ]; then
  group filter "$filter" || code=1
else
  pids=()
  group realtime-browser "$n.Realtime.Browser" & pids+=($!)
  group realtime-devices "$n.Realtime.A|$n.Realtime.C|$n.Realtime.D|$n.Realtime.E|$n.Realtime.H|$n.Realtime.I|$n.Realtime.L|$n.Realtime.M|$n.Realtime.P|$n.Realtime.R|$n.Realtime.S|$n.Realtime.W" & pids+=($!)
  group sync "$n.Sync" & pids+=($!)
  group security "$n.Auth|$n.Security|$n.Pairing|$n.Trust|$n.Tls|$n.Web" & pids+=($!)
  group rest "$n.Data|$n.Hosting|$n.Media|$n.Ops|$n.Releases|$n.Rendering" & pids+=($!)
  for p in "${pids[@]}"; do wait "$p" || code=1; done
fi
if [ -d "$work/repo/acme" ]; then
  chmod +x "$work/repo/acme/acme-e2e"
  "${as[@]}" "${clean[@]}" "$work/repo/acme/acme-e2e" --hub "$work/repo/run/MyriagentHub" --work "$work/acme-work" --cache "$work/acme-cache" || code=1
fi
exit "$code"
