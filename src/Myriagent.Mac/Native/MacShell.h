// Mac 版的原生外殼（libmacshell.dylib）給 C# 的 C 介面。
// 原則：這裡只放 AppKit／WebKit 才做得到的事，不放任何 app 的規則（規則在共用的 C# 程式）。
// 字串一律 UTF-8；傳回的字串與資料由呼叫端以 ms_free 釋放。沒有特別註明的函式都要在主執行緒呼叫。
// 座標一律是「主螢幕左上角為原點、往下為正」的點（point），和 Windows 版的視窗座標同方向；螢幕縮放由系統處理。
#pragma once
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#ifdef __OBJC__
/// 原生層自己用：排到主執行緒依序執行，對話框開著時照樣做（說明在 MacShell.m；不要用 dispatch_async 主佇列）
void MsAsync(void (^work)(void));
#endif

/// 外殼的事件（MsEvent 的 kind）；json 是 UTF-8 的 JSON 物件或純文字，看各事件
typedef enum {
  MS_READY = 1,              // 應用程式啟動完成（applicationDidFinishLaunching）
  MS_REOPEN = 2,             // 使用者點了 Dock 圖示或再開一次 app
  MS_QUIT_REQUESTED = 3,     // Cmd+Q、Dock 的「結束」；value=1 是登出、重新開機、關機（回 0 的話整個登出會被取消）。回傳 1 表示現在就可以結束
  MS_SESSION_END = 4,        // 系統登出、關機、重新開機（來不及等收尾）
  MS_THEME_CHANGED = 5,      // 系統切換深淺色
  MS_ACTIVE_CHANGED = 6,     // app 變成（value=1）或不再是（0）最前面的程式
  MS_WAKE = 7,               // 從睡眠醒來
  MS_SCREEN_UNSEEN = 8,      // 沒有人看得到畫面（鎖定、螢幕關閉、切換使用者）：value 1／0
  MS_MENU = 9,               // 選單列圖示或主選單的項目：json 是項目的 id
  MS_TRAY_OPENING = 10,      // 選單列圖示的選單要打開：C# 這時以 ms_tray_set_menu 換內容
  MS_NOTIFICATION_CLICK = 11,// 點了系統通知：json 是送出時的 id
  MS_OPEN_URLS = 12,         // 保留：以 app 開啟檔案或網址

  MS_WINDOW_CLOSE = 20,      // 使用者按了紅色按鈕（還沒關）：C# 決定要藏起來還是關掉
  MS_WINDOW_CLOSED = 21,     // 視窗關掉了
  MS_WINDOW_STATE = 22,      // 顯示、最小化、縮放、前景變了：value 是 MsWindowState 的旗標
  MS_WINDOW_FRAME = 23,      // 移動或改變大小
  MS_WEB_MESSAGE = 30,       // 網頁送來的訊息：json 是 {"m":原本的訊息,"files":[拖放的路徑…]}
  MS_WEB_LOADED = 31,        // 網頁載入完成
  MS_WEB_TITLE = 32,         // 網頁標題變了：json 是標題
  MS_WEB_NAVIGATE = 33,      // 要離開 app 的頁面（已取消）：json 是網址
  MS_WEB_CRASHED = 34,       // 網頁的顯示程序結束了
} MsEventKind;

typedef enum {
  MS_STATE_VISIBLE = 1,
  MS_STATE_MINIATURIZED = 2,
  MS_STATE_ZOOMED = 4,
  MS_STATE_KEY = 8,
  MS_STATE_FULLSCREEN = 16,
} MsWindowState;

/// 事件的回呼（主執行緒）；windowId 是 0 表示和視窗無關。回傳值只有 MS_QUIT_REQUESTED 用
typedef int32_t (*MsEventFn)(int32_t kind, int64_t windowId, const char *json, int64_t value);

/// 網頁要 app 的資源（主執行緒）：之後以 ms_scheme_reply 回覆（任何執行緒）
typedef void (*MsSchemeFn)(int64_t requestId, int64_t windowId, const char *url, const char *range);
/// 網頁取消了這個要求（換頁、影片停下）：之後的回覆會被略過
typedef void (*MsSchemeCancelFn)(int64_t requestId);

void ms_free(void *memory);

// ── 應用程式 ──
void ms_init(const char *appName, const char *scheme, MsEventFn onEvent, MsSchemeFn onScheme, MsSchemeCancelFn onCancel);
/// 進入主迴圈，直到 ms_stop；accessory＝不在 Dock 顯示（探針用）
void ms_run(int32_t accessory);
void ms_stop(void);
/// 在主執行緒依序執行（任何執行緒可以呼叫）
void ms_post(void (*fn)(void *), void *context);
int32_t ms_is_main_thread(void);
int32_t ms_is_dark(void);
int32_t ms_app_active(void);
void ms_activate(void);
/// 使用者多久沒碰鍵盤滑鼠（秒）
double ms_idle_seconds(void);
/// 滑鼠位置（點；左上角原點）
void ms_cursor(double *x, double *y);
/// 各螢幕的工作區（扣掉選單列與 Dock）：JSON 陣列 [{x,y,w,h}]，主螢幕在最前面
char *ms_screens(void);
int32_t ms_escape_down(void);
/// Dock 圖示的標記文字（空字串＝拿掉）；bounce 1＝跳一下、2＝一直跳到使用者回來
void ms_dock_badge(const char *text);
void ms_dock_bounce(int32_t critical);
void ms_lock_screen(void);
/// 沒有人看得到畫面（鎖定、螢幕關閉、切到別的使用者）
int32_t ms_screen_unseen(void);

// ── 視窗與網頁 ──
/// options：{x,y,w,h,minW,minH,title,url,dark,popout,maximized}；x 是 null 時置中
void ms_window_create(int64_t id, const char *options);
void ms_window_show(int64_t id, int32_t activate);
void ms_window_hide(int64_t id);
void ms_window_close(int64_t id);
void ms_window_minimize(int64_t id);
void ms_window_restore(int64_t id);
void ms_window_zoom(int64_t id, int32_t zoomed);
void ms_window_title(int64_t id, const char *title);
void ms_window_theme(int64_t id, int32_t dark);
/// 視窗外框的狀態顏色（0xRRGGBB）；-1＝沒有
void ms_window_border(int64_t id, int32_t rgb);
/// 浮在其他視窗上面（臨時對話獨立視窗的「釘在最上層」）
void ms_window_top(int64_t id, int32_t on);
void ms_window_set_frame(int64_t id, double x, double y, double w, double h);
/// 目前的外框與狀態旗標；沒有這個視窗回 -1。最小化、最大化時外框是還原後的
int32_t ms_window_get(int64_t id, double *x, double *y, double *w, double *h);
/// 這個螢幕座標下最上面的 app 視窗 id；別的程式或桌面是 0；app 的其他面板是 -1
int64_t ms_window_at(double x, double y);
void ms_web_load(int64_t id, const char *url);
void ms_web_reload(int64_t id);
/// 送訊息給網頁（JSON 文字）
void ms_web_post(int64_t id, const char *json);
/// 執行一段腳本，結果（JSON 文字或錯誤）以回呼交回；只給診斷與探針用
void ms_web_eval(int64_t id, const char *script, void (*done)(void *, const char *), void *context);
/// 網頁畫面存成 PNG；只給探針用
void ms_web_snapshot(int64_t id, const char *path, void (*done)(void *, const char *), void *context);

/// 回覆網頁的資源要求（任何執行緒）。headers 是 JSON 物件；分段送：第一次帶 status 與 headers（status 0 表示續傳），最後一次 finished=1
void ms_scheme_reply(int64_t requestId, int32_t status, const char *headers, const void *data, int64_t length, int32_t finished);

// ── 選單列圖示（同 Windows 的系統匣）──
/// badge：0 沒有、1 執行中、2 等你回應
void ms_tray_set(const char *tooltip, int32_t badge);
/// items：[{id,text,enabled,alert,separator}]
void ms_tray_set_menu(const char *items);
void ms_tray_remove(void);

// ── 對話框、剪貼簿、開啟 ──
/// options：{title,message,detail,buttons:[…],style:"warning"|"info"|"critical",window}；回傳按了第幾個（0 起），取消類的鍵也照順序
int32_t ms_alert(const char *options);
/// options：{kind:"files"|"folder"|"save",title,directory,name,window}；JSON 字串陣列，取消是 null
char *ms_file_dialog(const char *options);
int32_t ms_copy_text(const char *text);
int32_t ms_copy_file(const char *path);
int32_t ms_open(const char *pathOrUrl);
void ms_reveal(const char *path);
/// 以終端機開一個 .command 檔
int32_t ms_open_terminal(const char *commandFile);

// ── 通知與語音 ──
/// 系統通知；id 重複會取代前一則
void ms_notify(const char *id, const char *title, const char *body);
/// 念一句（非同步）；rate 是總倍速、pitch 是半音；started／finished 在主執行緒回呼
void ms_speak(const char *text, double rate, double semitones, void (*started)(void *), void (*finished)(void *), void *context);
void ms_speak_stop(void);

// ── 圖片（任何執行緒）──
/// 縮圖（圖片、影片、文件）：PNG；做不到回 NULL
void *ms_thumbnail(const char *path, int32_t size, int64_t *length);
/// 圖片的尺寸與方向（EXIF 1～8）；讀不了回 0
int32_t ms_image_info(const char *path, int32_t *width, int32_t *height, int32_t *orientation);
/// 解碼、轉正、縮到長邊 maxEdge 以內、鋪白底，存成 JPEG（quality 0～1）；成功回 1。maxEdge 0＝只確認整張解得開（不寫檔）
int32_t ms_image_convert(const char *path, const char *target, int32_t maxEdge, double quality);
// 送給別的裝置的圖：縮到長邊 maxEdge（0＝不縮）、轉正、sRGB；有透明的或不超過 keepPng 的用 PNG，其他用 JPEG（取小的）。data 不是 NULL 時讀它、否則讀 path；
// 解不開、CMYK、超過 maxPixels 回 NULL
void *ms_image_web(const char *path, const void *data, int64_t dataLength, int32_t maxEdge, int64_t maxPixels, int32_t keepPng, double quality, int64_t *length);
/// BGRA 畫面的一塊壓成 JPEG（遠端桌面的格子）
void *ms_jpeg(const void *bgra, int32_t stride, int32_t x, int32_t y, int32_t w, int32_t h, double quality, int64_t *length);

// ── 檔案系統（任何執行緒）──
/// 唯讀開啟（跟進連結、不等待）；失敗回 -1，missing 是不是因為不存在
int32_t ms_fd_open(const char *path, int32_t *missing);
/// 開好的檔現在的真實路徑（buffer 至少 1024 位元組）；成功回 1
int32_t ms_fd_path(int32_t fd, char *buffer);
/// 一般的檔或資料夾回 1；其他（管道、裝置）與失敗回 0。modified 是 1970 起的秒數
int32_t ms_fd_stat(int32_t fd, int32_t *directory, int64_t *links, int64_t *size, double *modified, uint64_t *device, uint64_t *inode);
/// 這個路徑所在的磁碟：1 本機、2 網路共用、0 路徑不存在、-1 讀不到
int32_t ms_volume_kind(const char *path);

// ── 裝置 ──
/// 喇叭音量 0～1、是否靜音；沒有播放裝置回 0
int32_t ms_audio_get(double *volume, int32_t *muted);
/// volume < 0 不改、muted < 0 不改
int32_t ms_audio_set(double volume, int32_t muted);
/// 每張顯示卡的使用率與記憶體：[{name,load,used,total}]
char *ms_gpus(void);

// ── 遠端桌面（被別台看）──
/// 權限：bit0 螢幕錄製、bit1 輔助使用；request 1＝沒有就請系統詢問
int32_t ms_desk_permissions(int32_t request);
/// 各螢幕（點）：[{id,x,y,w,h,primary,name}]
char *ms_desk_screens(void);
/// 開始擷取這個螢幕，縮到 width×height；回 1 成功
int32_t ms_desk_start(uint32_t displayId, int32_t width, int32_t height);
void ms_desk_stop(void);
/// 取最新的畫面（BGRA，寬×高×4）：1 有新畫面、0 沒有變化、-1 沒有在擷取或失敗（任何執行緒）
int32_t ms_desk_frame(void *bgra, int32_t width, int32_t height, int32_t force);
/// 游標：位置與形狀的代號；圖的 PNG 以 ms_desk_cursor_image 取
int32_t ms_desk_cursor(double *x, double *y, int64_t *shape);
void *ms_desk_cursor_image(double *hotX, double *hotY, int32_t *width, int32_t *height, int64_t *length);
void ms_desk_mouse(int32_t kind, double x, double y, int32_t button, int32_t clicks, double dx, double dy);
void ms_desk_key(uint16_t keyCode, int32_t down, uint64_t flags);
void ms_desk_text(const char *utf8);
void ms_desk_banner(const char *text, void (*disconnect)(void *), void *context);
void ms_desk_wake(void);
/// 被看的期間螢幕不要自己關、電腦不要睡
void ms_desk_keep_awake(int32_t on);

#ifdef __cplusplus
}
#endif
