// Mac 版的原生外殼：視窗、WKWebView、選單列圖示、對話框、剪貼簿、通知（介面見 MacShell.h）。
// 圖片、語音、音量、顯示卡在 MacMedia.m，遠端桌面在 MacDesk.m。以 tools/mac/build-native.sh 建成 libmacshell.dylib。
#import "MacShell.h"
#import <Cocoa/Cocoa.h>
#import <WebKit/WebKit.h>
#import <UserNotifications/UserNotifications.h>
#import <Carbon/Carbon.h>
#include <dlfcn.h>
#include <os/lock.h>
#import <objc/message.h>

static MsEventFn gEvent;
static MsSchemeFn gScheme;
static MsSchemeCancelFn gCancel;
static NSString *gAppName = @"App";
static NSString *gSchemeName = @"app";
static BOOL gRunning;
static BOOL gUnseen;
static id<NSObject> gActivity;

static int32_t Emit(int32_t kind, int64_t window, NSString *text, int64_t value) {
  return gEvent ? gEvent(kind, window, text.UTF8String, value) : 0;
}

/// 探針模式：跑自動驗證時這台常鎖著，畫面照樣要畫；MYRIAGENT_AGENT_PROBE_PRESENCE=1 時照一般的規則（驗證鎖定時停畫）
static BOOL Probing(void) {
  const char *probe = getenv("MYRIAGENT_AGENT_PROBE"), *presence = getenv("MYRIAGENT_AGENT_PROBE_PRESENCE");
  return probe && *probe && !(presence && *presence == '1');
}

static NSString *Str(const char *s) { return s ? ([NSString stringWithUTF8String:s] ?: @"") : @""; }


static id Json(const char *s) {
  if (!s) return nil;
  NSData *d = [NSData dataWithBytes:s length:strlen(s)];
  return [NSJSONSerialization JSONObjectWithData:d options:NSJSONReadingFragmentsAllowed error:nil];
}

static char *DupJson(id value) {
  NSData *d = value ? [NSJSONSerialization dataWithJSONObject:value options:NSJSONWritingFragmentsAllowed error:nil] : nil;
  if (!d) return NULL;
  char *out = malloc(d.length + 1);
  memcpy(out, d.bytes, d.length);
  out[d.length] = 0;
  return out;
}

static NSString *StrOf(NSDictionary *o, NSString *key) { id v = o[key]; return [v isKindOfClass:NSString.class] ? v : nil; }
static double NumOf(NSDictionary *o, NSString *key, double fallback) { id v = o[key]; return [v isKindOfClass:NSNumber.class] ? [v doubleValue] : fallback; }

void ms_free(void *memory) { free(memory); }

// ───────────────────────────── 主執行緒的工作佇列 ─────────────────────────────

/// 一次最多連續做多久，之後讓出來給畫面與鍵盤滑鼠
static const CFTimeInterval kWorkSlice = 0.008;

static os_unfair_lock gWorkLock = OS_UNFAIR_LOCK_INIT;
static NSMutableArray<dispatch_block_t> *gWork;
static CFRunLoopSourceRef gWorkSource;

static void SignalWork(void) {
  CFRunLoopSourceSignal(gWorkSource);
  CFRunLoopWakeUp(CFRunLoopGetMain());
}

static void RunWork(void *info) {
  CFAbsoluteTime until = CFAbsoluteTimeGetCurrent() + kWorkSlice;
  for (;;) {
    os_unfair_lock_lock(&gWorkLock);
    dispatch_block_t work = gWork.firstObject;
    if (work) [gWork removeObjectAtIndex:0];
    BOOL more = gWork.count > 0;
    os_unfair_lock_unlock(&gWorkLock);
    if (!work) return;
    // 這一件可能開對話框、自己跑一圈主迴圈：剩下的要在那一圈裡接著做
    if (more) SignalWork();
    @autoreleasepool { work(); }
    if (!more || CFAbsoluteTimeGetCurrent() >= until) return;
  }
}

/// 排到主執行緒依序執行（任何執行緒都可以叫）。不用 dispatch_async(主佇列)：主佇列的工作裡開了對話框（runModal 自己跑一圈主迴圈）時，
/// 系統不會再執行主佇列後面的工作，對話框開著的期間整個 app 的更新都停住。這裡以主迴圈的來源觸發，巢狀的那一圈照樣接著做
void MsAsync(dispatch_block_t work) {
  static dispatch_once_t once;
  dispatch_once(&once, ^{
    gWork = [NSMutableArray array];
    CFRunLoopSourceContext context = {0};
    context.perform = RunWork;
    gWorkSource = CFRunLoopSourceCreate(NULL, 0, &context);
    CFRunLoopAddSource(CFRunLoopGetMain(), gWorkSource, kCFRunLoopCommonModes);
  });
  os_unfair_lock_lock(&gWorkLock);
  [gWork addObject:[work copy]];
  os_unfair_lock_unlock(&gWorkLock);
  SignalWork();
}

// ───────────────────────────── 座標：主螢幕左上角為原點 ─────────────────────────────

static CGFloat PrimaryHeight(void) { NSScreen *s = NSScreen.screens.firstObject; return s ? NSMaxY(s.frame) : 0; }
static NSRect FlipToCocoa(double x, double y, double w, double h) { return NSMakeRect(x, PrimaryHeight() - y - h, w, h); }
static NSRect FlipFromCocoa(NSRect r) { return NSMakeRect(r.origin.x, PrimaryHeight() - NSMaxY(r), r.size.width, r.size.height); }

// ───────────────────────────── 視窗 ─────────────────────────────

@class MsWindow;

/// 蓋在網頁上面、只畫外框的一層（不接滑鼠）
@interface MsBorderView : NSView
@end
@implementation MsBorderView
- (NSView *)hitTest:(NSPoint)point { return nil; }
- (BOOL)isOpaque { return NO; }
@end

/// 拖放與貼上檔案時，先把檔案的完整路徑告訴網頁端的墊片（網頁的 File 物件沒有路徑）
@interface MsWebView : WKWebView
@end
@implementation MsWebView
- (void)offerPaths:(NSPasteboard *)pasteboard {
  [self offerFiles:[pasteboard readObjectsForClasses:@[ NSURL.class ] options:@{NSPasteboardURLReadingFileURLsOnlyKey : @YES}] then:nil];
}
- (void)offerFiles:(NSArray<NSURL *> *)urls then:(void (^)(void))done {
  NSMutableArray *list = [NSMutableArray array];
  for (NSURL *u in urls) {
    NSURL *file = u.filePathURL ?: u;   // 檔案參照網址（file:///.file/id=…）換成真的路徑
    if (!file.path.length) continue;
    NSDictionary *info = [file resourceValuesForKeys:@[ NSURLIsDirectoryKey, NSURLFileSizeKey ] error:nil];
    [list addObject:@{
      @"name" : [file.path.lastPathComponent precomposedStringWithCanonicalMapping], @"path" : file.path, @"dir" : @([info[NSURLIsDirectoryKey] boolValue]),
      @"size" : info[NSURLFileSizeKey] ?: NSNull.null
    }];
  }
  NSData *json = [NSJSONSerialization dataWithJSONObject:list options:0 error:nil];
  [self evaluateJavaScript:[NSString stringWithFormat:@"window.__msPaths&&window.__msPaths(%@)", [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]]
         completionHandler:^(id value, NSError *error) { if (done) done(); }];
}
- (BOOL)performDragOperation:(id<NSDraggingInfo>)sender {
  [self offerPaths:sender.draggingPasteboard];
  return [super performDragOperation:sender];
}
- (void)paste:(id)sender {
  [self offerPaths:NSPasteboard.generalPasteboard];
  // WKWebView 的 paste: 沒有宣告在公開標頭，照樣有實作
  struct objc_super target = {self, WKWebView.class};
  ((void (*)(struct objc_super *, SEL, id))objc_msgSendSuper)(&target, _cmd, sender);
}
@end

@interface MsWindow : NSWindow <NSWindowDelegate, WKNavigationDelegate, WKUIDelegate, WKScriptMessageHandler>
@property int64_t msId;
@property(strong) MsWebView *web;
@property(strong) MsBorderView *border;
@property(strong) NSMutableArray<NSString *> *pending;
@property BOOL flushing;
@property BOOL popout;
@property(copy) NSString *startUrl;
@property BOOL hideAfterFullScreen;
@end

static NSMutableDictionary<NSNumber *, MsWindow *> *gWindows;
static MsWindow *Win(int64_t id_) { return gWindows[@(id_)]; }

static int32_t StateOf(NSWindow *w) {
  int32_t s = 0;
  if (w.isVisible) s |= MS_STATE_VISIBLE;
  if (w.isMiniaturized) s |= MS_STATE_MINIATURIZED;
  if (!(w.styleMask & NSWindowStyleMaskFullScreen) && w.isZoomed) s |= MS_STATE_ZOOMED;
  if (w.isKeyWindow && NSApp.isActive) s |= MS_STATE_KEY;
  if (w.styleMask & NSWindowStyleMaskFullScreen) s |= MS_STATE_FULLSCREEN;
  return s;
}

/// 墊片：讓網頁看到和 WebView2 一樣的 window.chrome.webview（Web/transport.js 不必分平台）。
/// 檔案的路徑：網頁的 File 沒有路徑，原生層在拖放、貼上、選檔時先給一份（__msPaths：拖進來或選的檔案與資料夾）。檔案一到網頁（drop、change 事件、
/// 走訪拖進來的資料夾）就對好、記在那個 File 上——之後才上傳的（排隊中的）不會被後來拖進來的同名檔蓋掉。資料夾裡的檔以相對路徑（第一段是資料夾名稱）接出來
static NSString *const kShim =
    @"(()=>{const h=window.webkit.messageHandlers.myriagent,ls=[],known=[],pathOf=new WeakMap();"
     "const nfc=(s)=>String(s||'').normalize('NFC');"
     "const under=(rel)=>{const p=rel.split('/').filter(Boolean),d=known.find((k)=>k.dir&&k.name===nfc(p[0]));return d&&p.length>1?d.path+'/'+p.slice(1).join('/'):null;};"
     "const find=(f)=>{if(!f)return null;if(pathOf.has(f))return pathOf.get(f);if(f.webkitRelativePath)return under(f.webkitRelativePath);"
     "const n=nfc(f.name),same=known.filter((k)=>!k.dir&&k.name===n),k=same.find((x)=>x.size===f.size)||same.find((x)=>x.size==null);return k?k.path:null;};"
     "const bind=(files)=>{for(const f of Array.from(files||[])){const p=find(f);if(p)pathOf.set(f,p);}};"
     "window.addEventListener('drop',(e)=>bind(e.dataTransfer&&e.dataTransfer.files),true);"
     "window.addEventListener('paste',(e)=>bind(e.clipboardData&&e.clipboardData.files),true);"
     "window.addEventListener('change',(e)=>{if(e.target&&e.target.type==='file')bind(e.target.files);},true);"
     "const FE=window.FileSystemFileEntry;if(FE){const read=FE.prototype.file;FE.prototype.file=function(ok,bad){const rel=this.fullPath;"
     "return read.call(this,(f)=>{const p=rel.split('/').filter(Boolean).length>1?under(rel):find(f);if(p)pathOf.set(f,p);ok(f);},bad);};}"
     "const send=(m,files)=>h.postMessage(JSON.stringify(files?{m,files}:{m}));"
     "const wv={postMessage(m){send(m);},"
     "postMessageWithAdditionalObjects(m,objects){"
     "const paths=Array.from(objects||[]).map(find);"
     "if(!paths.length||paths.some((p)=>!p))throw new TypeError('additional File object is not a file on the disk');send(m,paths);},"
     "addEventListener(t,f){if(t==='message')ls.push(f);},"
     "removeEventListener(t,f){const i=ls.indexOf(f);if(i>=0)ls.splice(i,1);}};"
     "window.__msPaths=(list)=>{known.unshift(...list);known.length=Math.min(known.length,5000);};"
     "window.__msRecv=(list)=>{for(const data of list){for(const f of ls.slice()){try{f({data});}catch(e){setTimeout(()=>{throw e;});}}}};"
     "window.chrome=Object.assign(window.chrome||{},{webview:wv});"
     "document.documentElement&&document.documentElement.setAttribute('data-platform','mac');"
     "new MutationObserver((_,o)=>{if(document.documentElement){document.documentElement.setAttribute('data-platform','mac');o.disconnect();}}).observe(document,{childList:true});"
     "})();";

// ───────────────────────────── 網頁資源（自訂網址） ─────────────────────────────

@interface MsScheme : NSObject <WKURLSchemeHandler>
@end

static NSMutableDictionary<NSNumber *, id<WKURLSchemeTask>> *gTasks;
static int64_t gNextTask = 1;

@implementation MsScheme
- (void)webView:(WKWebView *)webView startURLSchemeTask:(id<WKURLSchemeTask>)task {
  int64_t key = gNextTask++;
  gTasks[@(key)] = task;
  MsWindow *w = (MsWindow *)webView.window;
  int64_t windowId = [w isKindOfClass:MsWindow.class] ? w.msId : 0;
  if (!windowId)
    for (MsWindow *candidate in gWindows.allValues)
      if (candidate.web == webView) windowId = candidate.msId;
  if (gScheme) gScheme(key, windowId, task.request.URL.absoluteString.UTF8String, [task.request valueForHTTPHeaderField:@"Range"].UTF8String);
}
- (void)webView:(WKWebView *)webView stopURLSchemeTask:(id<WKURLSchemeTask>)task {
  for (NSNumber *key in [gTasks allKeysForObject:task]) {
    [gTasks removeObjectForKey:key];
    if (gCancel) gCancel(key.longLongValue);
  }
}
@end

void ms_scheme_reply(int64_t requestId, int32_t status, const char *headers, const void *data, int64_t length, int32_t finished) {
  // C# 的執行緒沒有自己的 autorelease pool：沒有這一層，每一段的資料都留到執行緒結束
  @autoreleasepool {
  NSDictionary *head = status ? Json(headers) : nil;
  NSData *body = data && length > 0 ? [NSData dataWithBytes:data length:(NSUInteger)length] : nil;
  MsAsync(^{
    id<WKURLSchemeTask> task = gTasks[@(requestId)];
    if (!task) return;   // 已經取消：再呼叫 task 會丟例外
    @try {
      if (status) {
        NSHTTPURLResponse *r = [[NSHTTPURLResponse alloc] initWithURL:task.request.URL statusCode:status HTTPVersion:@"HTTP/1.1" headerFields:head ?: @{}];
        [task didReceiveResponse:r];
      }
      if (body) [task didReceiveData:body];
      if (finished) {
        [gTasks removeObjectForKey:@(requestId)];
        [task didFinish];
      }
    } @catch (NSException *e) {
      [gTasks removeObjectForKey:@(requestId)];
    }
  });
  }
}

@implementation MsWindow
- (BOOL)canBecomeKeyWindow { return YES; }
- (BOOL)canBecomeMainWindow { return YES; }

- (void)report { Emit(MS_WINDOW_STATE, self.msId, nil, StateOf(self)); }

- (BOOL)windowShouldClose:(NSWindow *)sender {
  Emit(MS_WINDOW_CLOSE, self.msId, nil, 0);
  return NO;   // 要藏起來還是關掉由 C# 決定
}
- (void)windowWillClose:(NSNotification *)n {
  int64_t key = self.msId;
  [self.web.configuration.userContentController removeAllScriptMessageHandlers];
  [self.web stopLoading];
  self.web.navigationDelegate = nil;
  self.web.UIDelegate = nil;
  [self.web removeObserver:self forKeyPath:@"title"];
  [gWindows removeObjectForKey:@(key)];
  Emit(MS_WINDOW_CLOSED, key, nil, 0);
}
- (void)windowDidMiniaturize:(NSNotification *)n { [self report]; }
- (void)windowDidDeminiaturize:(NSNotification *)n { [self report]; }
- (void)windowDidBecomeKey:(NSNotification *)n { [self report]; }
- (void)windowDidResignKey:(NSNotification *)n { [self report]; }
- (void)windowDidEnterFullScreen:(NSNotification *)n { [self report]; }
- (void)windowDidExitFullScreen:(NSNotification *)n {
  if (self.hideAfterFullScreen) {
    self.hideAfterFullScreen = NO;
    [self orderOut:nil];
  }
  [self report];
}
- (void)windowDidChangeOcclusionState:(NSNotification *)n { [self report]; }
- (void)windowDidMove:(NSNotification *)n { Emit(MS_WINDOW_FRAME, self.msId, nil, 0); }
- (void)windowDidEndLiveResize:(NSNotification *)n { Emit(MS_WINDOW_FRAME, self.msId, nil, 0); }

- (void)observeValueForKeyPath:(NSString *)path ofObject:(id)object change:(NSDictionary *)change context:(void *)context {
  if ([path isEqual:@"title"]) Emit(MS_WEB_TITLE, self.msId, self.web.title ?: @"", 0);
}

- (void)userContentController:(WKUserContentController *)c didReceiveScriptMessage:(WKScriptMessage *)message {
  if (!message.frameInfo.isMainFrame || ![message.frameInfo.securityOrigin.protocol isEqual:gSchemeName]) return;
  if ([message.body isKindOfClass:NSString.class]) Emit(MS_WEB_MESSAGE, self.msId, message.body, 0);
}

- (void)webView:(WKWebView *)w decidePolicyForNavigationAction:(WKNavigationAction *)a decisionHandler:(void (^)(WKNavigationActionPolicy))done {
  NSURL *u = a.request.URL;
  // 影片放在同源的 about:blank iframe 裡（Web/framedvideo.js）
  if ((a.targetFrame && !a.targetFrame.isMainFrame) && ([u.scheme isEqual:@"about"] || [u.scheme isEqual:gSchemeName])) { done(WKNavigationActionPolicyAllow); return; }
  if ([u.scheme isEqual:gSchemeName] && ([u.path isEqual:@"/index.html"] || u.path.length <= 1)) { done(WKNavigationActionPolicyAllow); return; }
  done(WKNavigationActionPolicyCancel);
  if (![u.scheme isEqual:@"file"] && ![u.scheme isEqual:@"about"]) Emit(MS_WEB_NAVIGATE, self.msId, u.absoluteString, 0);
}
- (void)webView:(WKWebView *)w didFinishNavigation:(WKNavigation *)n { Emit(MS_WEB_LOADED, self.msId, nil, 0); }
- (void)webViewWebContentProcessDidTerminate:(WKWebView *)w { Emit(MS_WEB_CRASHED, self.msId, nil, 0); }
- (WKWebView *)webView:(WKWebView *)w createWebViewWithConfiguration:(WKWebViewConfiguration *)c forNavigationAction:(WKNavigationAction *)a windowFeatures:(WKWindowFeatures *)f {
  if (a.request.URL.absoluteString.length) Emit(MS_WEB_NAVIGATE, self.msId, a.request.URL.absoluteString, 0);
  return nil;
}
// 輸入區的語音訊息：app 自己的頁面要用麥克風時直接允許（系統自己還會問使用者一次）
- (void)webView:(WKWebView *)w requestMediaCapturePermissionForOrigin:(WKSecurityOrigin *)o initiatedByFrame:(WKFrameInfo *)f type:(WKMediaCaptureType)t
    decisionHandler:(void (^)(WKPermissionDecision))done {
  done([o.protocol isEqual:gSchemeName] && t == WKMediaCaptureTypeMicrophone ? WKPermissionDecisionGrant : WKPermissionDecisionDeny);
}
- (void)webView:(WKWebView *)w runJavaScriptAlertPanelWithMessage:(NSString *)m initiatedByFrame:(WKFrameInfo *)f completionHandler:(void (^)(void))done {
  NSAlert *a = [NSAlert new];
  a.messageText = gAppName;
  a.informativeText = m ?: @"";
  [a runModal];
  done();
}
- (void)webView:(WKWebView *)w runJavaScriptConfirmPanelWithMessage:(NSString *)m initiatedByFrame:(WKFrameInfo *)f completionHandler:(void (^)(BOOL))done {
  NSAlert *a = [NSAlert new];
  a.messageText = gAppName;
  a.informativeText = m ?: @"";
  [a addButtonWithTitle:@"確定"];
  [a addButtonWithTitle:@"取消"];
  done([a runModal] == NSAlertFirstButtonReturn);
}
- (void)webView:(WKWebView *)w runOpenPanelWithParameters:(WKOpenPanelParameters *)p initiatedByFrame:(WKFrameInfo *)f completionHandler:(void (^)(NSArray<NSURL *> *))done {
  NSOpenPanel *panel = [NSOpenPanel openPanel];
  panel.allowsMultipleSelection = p.allowsMultipleSelection;
  panel.canChooseDirectories = p.allowsDirectories;
  panel.canChooseFiles = !p.allowsDirectories;   // 選資料夾的那一種（webkitdirectory）只收資料夾，同 Windows
  if ([panel runModal] != NSModalResponseOK) { done(nil); return; }
  NSArray<NSURL *> *urls = panel.URLs;
  // 路徑先到網頁（墊片），網頁才收到選好的檔
  [self.web offerFiles:urls then:^{ done(urls); }];
}

- (void)flush {
  self.flushing = NO;
  if (!self.pending.count) return;
  NSString *list = [NSString stringWithFormat:@"[%@]", [self.pending componentsJoinedByString:@","]];
  [self.pending removeAllObjects];
  // 以參數傳字串、在網頁裡 JSON.parse：不必跳脫、不被當成腳本解析；同一輪排著的合成一次，順序不變
  [self.web callAsyncJavaScript:@"window.__msRecv&&window.__msRecv(JSON.parse(s))" arguments:@{@"s" : list} inFrame:nil inContentWorld:WKContentWorld.pageWorld
              completionHandler:nil];
}
@end

static NSColor *Background(BOOL dark) {
  return dark ? [NSColor colorWithSRGBRed:0x18 / 255.0 green:0x18 / 255.0 blue:0x1B / 255.0 alpha:1] : [NSColor colorWithSRGBRed:0xF7 / 255.0 green:0xF7 / 255.0 blue:0xF8 / 255.0 alpha:1];
}

void ms_window_theme(int64_t id_, int32_t dark) {
  MsWindow *w = Win(id_);
  w.appearance = [NSAppearance appearanceNamed:dark ? NSAppearanceNameDarkAqua : NSAppearanceNameAqua];
  w.backgroundColor = Background(dark);
  w.web.underPageBackgroundColor = Background(dark);
}

static MsScheme *gSchemeHandler;

void ms_window_create(int64_t id_, const char *options) {
  NSDictionary *o = Json(options) ?: @{};
  double w = NumOf(o, @"w", 1500), h = NumOf(o, @"h", 940);
  BOOL placed = [o[@"x"] isKindOfClass:NSNumber.class];
  NSRect frame = placed ? FlipToCocoa(NumOf(o, @"x", 0), NumOf(o, @"y", 0), w, h) : NSMakeRect(0, 0, w, h);
  NSWindowStyleMask style = NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable;
  MsWindow *win = [[MsWindow alloc] initWithContentRect:NSMakeRect(0, 0, w, h) styleMask:style backing:NSBackingStoreBuffered defer:NO];
  win.releasedWhenClosed = NO;
  win.msId = id_;
  win.pending = [NSMutableArray array];
  win.popout = [o[@"popout"] boolValue];
  win.delegate = win;
  win.title = StrOf(o, @"title") ?: gAppName;
  win.titlebarAppearsTransparent = YES;   // 標題列和介面頂列同一個底色
  win.tabbingMode = NSWindowTabbingModeDisallowed;
  win.collectionBehavior = NSWindowCollectionBehaviorFullScreenPrimary;
  win.minSize = NSMakeSize(NumOf(o, @"minW", 480), NumOf(o, @"minH", 420));

  WKWebViewConfiguration *cfg = [WKWebViewConfiguration new];
  [cfg setURLSchemeHandler:gSchemeHandler forURLScheme:gSchemeName];
  cfg.mediaTypesRequiringUserActionForPlayback = WKAudiovisualMediaTypeNone;
  cfg.preferences.javaScriptCanOpenWindowsAutomatically = NO;
  cfg.preferences.elementFullscreenEnabled = YES;
  cfg.preferences.tabFocusesLinks = YES;
  // 藏起來的視窗照樣收訊息（不是整個停住），叫回來時內容是最新的
  if (@available(macOS 14.0, *)) cfg.preferences.inactiveSchedulingPolicy = WKInactiveSchedulingPolicyNone;
  [cfg.userContentController addScriptMessageHandler:win name:@"myriagent"];
  [cfg.userContentController addUserScript:[[WKUserScript alloc] initWithSource:kShim injectionTime:WKUserScriptInjectionTimeAtDocumentStart forMainFrameOnly:YES]];
  MsWebView *web = [[MsWebView alloc] initWithFrame:NSMakeRect(0, 0, w, h) configuration:cfg];
  web.navigationDelegate = win;
  web.UIDelegate = win;
  web.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
  web.allowsMagnification = NO;
  web.allowsBackForwardNavigationGestures = NO;
  if (getenv("MYRIAGENT_AGENT_DEVTOOLS") || getenv("MYRIAGENT_AGENT_PROBE"))
    if (@available(macOS 13.3, *)) web.inspectable = YES;
  // 沒有公開的開關：視窗被蓋住、鎖定時 WebKit 自己停畫
  SEL occlusion = NSSelectorFromString(@"_setWindowOcclusionDetectionEnabled:");
  if (Probing() && [web respondsToSelector:occlusion]) ((void (*)(id, SEL, BOOL))objc_msgSend)(web, occlusion, NO);
  [web addObserver:win forKeyPath:@"title" options:0 context:NULL];
  win.web = web;

  NSView *content = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, w, h)];
  [content addSubview:web];
  MsBorderView *border = [[MsBorderView alloc] initWithFrame:content.bounds];
  border.wantsLayer = YES;
  border.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
  border.hidden = YES;
  [content addSubview:border];
  win.border = border;
  win.contentView = content;
  win.initialFirstResponder = web;
  gWindows[@(id_)] = win;
  ms_window_theme(id_, [o[@"dark"] boolValue]);
  if (placed) [win setFrame:frame display:NO];
  else [win center];
  if ([o[@"maximized"] boolValue] && !win.isZoomed) [win zoom:nil];
  NSString *url = StrOf(o, @"url");
  if (url) {
    win.startUrl = url;
    [web loadRequest:[NSURLRequest requestWithURL:[NSURL URLWithString:url]]];
  }
}

void ms_window_show(int64_t id_, int32_t activate) {
  MsWindow *w = Win(id_);
  if (!w) return;
  w.hideAfterFullScreen = NO;
  if (activate) {
    [NSApp activateIgnoringOtherApps:YES];
    if (w.isMiniaturized) [w deminiaturize:nil];
    [w makeKeyAndOrderFront:nil];
    [w makeFirstResponder:w.web];
  } else if (!w.isVisible && !w.isMiniaturized) {
    if (NSApp.isActive) [w orderFront:nil];
    else [w orderBack:nil];
  }
  [w report];
}
void ms_window_hide(int64_t id_) {
  MsWindow *w = Win(id_);
  if (w.isVisible && (w.styleMask & NSWindowStyleMaskFullScreen)) {
    // 全螢幕的視窗直接藏起來會留下一個空的黑色空間：先離開全螢幕，離開了再藏
    w.hideAfterFullScreen = YES;
    [w toggleFullScreen:nil];
    return;
  }
  [w orderOut:nil];
  [w report];
}
void ms_window_close(int64_t id_) { [Win(id_) close]; }
void ms_window_minimize(int64_t id_) { [Win(id_) miniaturize:nil]; }
void ms_window_restore(int64_t id_) { MsWindow *w = Win(id_); if (w.isMiniaturized) [w deminiaturize:nil]; }
void ms_window_zoom(int64_t id_, int32_t zoomed) { MsWindow *w = Win(id_); if (w && w.isZoomed != (zoomed != 0)) [w zoom:nil]; }
void ms_window_title(int64_t id_, const char *title) { Win(id_).title = Str(title); }
void ms_window_border(int64_t id_, int32_t rgb) {
  MsWindow *w = Win(id_);
  if (!w) return;
  w.border.hidden = rgb < 0;
  if (rgb >= 0) {
    w.border.layer.borderWidth = 2;
    w.border.layer.borderColor = [NSColor colorWithSRGBRed:((rgb >> 16) & 255) / 255.0 green:((rgb >> 8) & 255) / 255.0 blue:(rgb & 255) / 255.0 alpha:1].CGColor;
  }
}
void ms_window_top(int64_t id_, int32_t on) { Win(id_).level = on ? NSFloatingWindowLevel : NSNormalWindowLevel; }
void ms_window_set_frame(int64_t id_, double x, double y, double w, double h) { [Win(id_) setFrame:FlipToCocoa(x, y, w, h) display:YES]; }
int32_t ms_window_get(int64_t id_, double *x, double *y, double *w, double *h) {
  MsWindow *win = Win(id_);
  if (!win) return -1;
  NSRect r = FlipFromCocoa(win.frame);
  *x = r.origin.x; *y = r.origin.y; *w = r.size.width; *h = r.size.height;
  return StateOf(win);
}
int64_t ms_window_at(double x, double y) {
  NSPoint p = NSMakePoint(x, PrimaryHeight() - y);
  NSInteger number = [NSWindow windowNumberAtPoint:p belowWindowWithWindowNumber:0];
  NSWindow *w = number > 0 ? [NSApp windowWithWindowNumber:number] : nil;
  if (!w) return 0;
  return [w isKindOfClass:MsWindow.class] ? ((MsWindow *)w).msId : -1;
}
void ms_web_load(int64_t id_, const char *url) {
  MsWindow *w = Win(id_);
  w.startUrl = Str(url);   // 重新載入（顯示程序結束之後）用
  [w.web loadRequest:[NSURLRequest requestWithURL:[NSURL URLWithString:w.startUrl]]];
}
void ms_web_reload(int64_t id_) {
  MsWindow *w = Win(id_);
  if (!w) return;
  [w.pending removeAllObjects];
  // 顯示程序結束之後 reload 有時沒有動作：直接重新載入一開始的網址
  if (w.startUrl) [w.web loadRequest:[NSURLRequest requestWithURL:[NSURL URLWithString:w.startUrl]]];
  else [w.web reload];
}
void ms_web_post(int64_t id_, const char *json) {
  MsWindow *w = Win(id_);
  NSString *text = json ? [NSString stringWithUTF8String:json] : nil;
  if (!w || !text) return;
  [w.pending addObject:text];
  if (w.flushing) return;
  w.flushing = YES;
  MsAsync(^{ [w flush]; });
}
void ms_web_eval(int64_t id_, const char *script, void (*done)(void *, const char *), void *context) {
  MsWindow *w = Win(id_);
  if (!w) { if (done) done(context, "{\"error\":\"no window\"}"); return; }
  [w.web callAsyncJavaScript:Str(script) arguments:nil inFrame:nil inContentWorld:WKContentWorld.pageWorld
           completionHandler:^(id value, NSError *error) {
             char *text = error ? DupJson(@{@"error" : [NSString stringWithFormat:@"%@", error.userInfo[@"WKJavaScriptExceptionMessage"] ?: error.localizedDescription]})
                                : DupJson(@{@"value" : [value isKindOfClass:NSString.class] || [value isKindOfClass:NSNumber.class] || [value isKindOfClass:NSArray.class] || [value isKindOfClass:NSDictionary.class] ? value : NSNull.null});
             if (done) done(context, text ?: "{\"error\":\"unserializable\"}");
             free(text);
           }];
}
void ms_web_snapshot(int64_t id_, const char *path, void (*done)(void *, const char *), void *context) {
  NSString *target = Str(path);
  [Win(id_).web takeSnapshotWithConfiguration:nil completionHandler:^(NSImage *image, NSError *error) {
    NSString *problem = error.localizedDescription;
    if (image) {
      NSBitmapImageRep *rep = [[NSBitmapImageRep alloc] initWithData:image.TIFFRepresentation];
      if (![[rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}] writeToFile:target atomically:YES]) problem = @"寫不了檔";
    }
    if (done) done(context, problem.UTF8String);
  }];
}

// ───────────────────────────── 選單列圖示 ─────────────────────────────

@interface MsTray : NSObject <NSMenuDelegate>
@property(strong) NSStatusItem *item;
@property(strong) NSMenu *menu;
@end
static MsTray *gTray;
static NSArray *gTrayItems;

static NSImage *TrayImage(int32_t badge) {
  NSString *file = [NSBundle.mainBundle pathForResource:@"tray" ofType:@"png"];
  NSImage *base = file ? [[NSImage alloc] initWithContentsOfFile:file] : [NSImage imageWithSystemSymbolName:@"sparkles" accessibilityDescription:nil];
  base.size = NSMakeSize(18, 18);
  if (!badge) { base.template = YES; return base; }
  base.template = YES;
  NSColor *dot = badge == 2 ? NSColor.systemOrangeColor : NSColor.systemGreenColor;
  NSImage *out = [NSImage imageWithSize:NSMakeSize(20, 18) flipped:NO drawingHandler:^BOOL(NSRect r) {
    // 有狀態點時不能當成範本圖（會整張變單色）：圖示自己照選單列的深淺上色
    NSImage *tinted = [base copy];
    [tinted lockFocus];
    [NSColor.labelColor set];
    NSRectFillUsingOperation(NSMakeRect(0, 0, 18, 18), NSCompositingOperationSourceAtop);
    [tinted unlockFocus];
    [tinted drawInRect:NSMakeRect(0, 0, 18, 18)];
    [dot setFill];
    [[NSBezierPath bezierPathWithOvalInRect:NSMakeRect(13, 0, 7, 7)] fill];
    return YES;
  }];
  out.template = NO;
  return out;
}

static void FillMenu(NSMenu *menu, NSArray *items, id target) {
  [menu removeAllItems];
  menu.autoenablesItems = NO;
  for (NSDictionary *o in items) {
    if ([o[@"separator"] boolValue]) { [menu addItem:NSMenuItem.separatorItem]; continue; }
    NSMenuItem *item = [[NSMenuItem alloc] initWithTitle:StrOf(o, @"text") ?: @"" action:@selector(pick:) keyEquivalent:@""];
    item.target = target;
    item.representedObject = StrOf(o, @"id");
    item.enabled = o[@"enabled"] ? [o[@"enabled"] boolValue] : YES;
    if ([o[@"alert"] boolValue])
      item.attributedTitle = [[NSAttributedString alloc] initWithString:item.title attributes:@{NSForegroundColorAttributeName : NSColor.systemRedColor, NSFontAttributeName : [NSFont menuFontOfSize:0]}];
    [menu addItem:item];
  }
}

@implementation MsTray
- (void)menuNeedsUpdate:(NSMenu *)menu { Emit(MS_TRAY_OPENING, 0, nil, 0); FillMenu(menu, gTrayItems, self); }
- (void)pick:(NSMenuItem *)item { Emit(MS_MENU, 0, item.representedObject, 0); }
@end

void ms_tray_set(const char *tooltip, int32_t badge) {
  if (!gTray) {
    gTray = [MsTray new];
    gTray.item = [NSStatusBar.systemStatusBar statusItemWithLength:NSVariableStatusItemLength];
    gTray.menu = [NSMenu new];
    gTray.menu.delegate = gTray;
    gTray.item.menu = gTray.menu;
  }
  gTray.item.button.image = TrayImage(badge);
  gTray.item.button.toolTip = Str(tooltip);
}
void ms_tray_set_menu(const char *items) { id v = Json(items); gTrayItems = [v isKindOfClass:NSArray.class] ? v : @[]; }
void ms_tray_remove(void) {
  if (gTray) [NSStatusBar.systemStatusBar removeStatusItem:gTray.item];
  gTray = nil;
}

// ───────────────────────────── 應用程式 ─────────────────────────────

@interface MsApp : NSObject <NSApplicationDelegate, UNUserNotificationCenterDelegate>
@end
static MsApp *gApp;

static void RefreshUnseen(void) {
  BOOL now = ms_screen_unseen() != 0;
  if (now == gUnseen) return;
  gUnseen = now;
  Emit(MS_SCREEN_UNSEEN, 0, nil, now);
}

static CFAbsoluteTime gPowerOffAt;

/// 這次的結束是不是登出、重新開機、關機：系統送來的結束事件帶著原因；沒帶的看系統是不是剛說過要關（選單與快速鍵的結束沒有事件，不算）
static BOOL SessionEnding(void) {
  NSAppleEventDescriptor *e = NSAppleEventManager.sharedAppleEventManager.currentAppleEvent;
  if (!e || e.eventID != kAEQuitApplication) return NO;
  NSAppleEventDescriptor *why = [e attributeDescriptorForKeyword:kAEQuitReason];
  switch (why.typeCodeValue ?: why.enumCodeValue) {
    case kAEQuitAll: case kAEShutDown: case kAERestart: case kAEReallyLogOut:
      return YES;
    default:
      return gPowerOffAt > 0 && CFAbsoluteTimeGetCurrent() - gPowerOffAt < 60;
  }
}

@implementation MsApp
- (void)applicationDidFinishLaunching:(NSNotification *)n {
  NSNotificationCenter *wc = NSWorkspace.sharedWorkspace.notificationCenter;
  for (NSNotificationName name in @[ NSWorkspaceScreensDidSleepNotification, NSWorkspaceScreensDidWakeNotification, NSWorkspaceSessionDidResignActiveNotification, NSWorkspaceSessionDidBecomeActiveNotification ])
    [wc addObserverForName:name object:nil queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *x) { RefreshUnseen(); }];
  [wc addObserverForName:NSWorkspaceDidWakeNotification object:nil queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *x) { Emit(MS_WAKE, 0, nil, 0); RefreshUnseen(); }];
  [wc addObserverForName:NSWorkspaceWillPowerOffNotification object:nil queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *x) {
    gPowerOffAt = CFAbsoluteTimeGetCurrent();
    Emit(MS_SESSION_END, 0, nil, 0);
  }];
  NSDistributedNotificationCenter *dc = NSDistributedNotificationCenter.defaultCenter;
  for (NSString *name in @[ @"com.apple.screenIsLocked", @"com.apple.screenIsUnlocked" ])
    [dc addObserverForName:name object:nil queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *x) {
      dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 200 * NSEC_PER_MSEC), dispatch_get_main_queue(), ^{ RefreshUnseen(); });
    }];
  [NSApp addObserver:self forKeyPath:@"effectiveAppearance" options:0 context:NULL];
  gUnseen = ms_screen_unseen() != 0;
  Emit(MS_READY, 0, nil, 0);
}
- (void)observeValueForKeyPath:(NSString *)p ofObject:(id)o change:(NSDictionary *)c context:(void *)x { Emit(MS_THEME_CHANGED, 0, nil, ms_is_dark()); }
- (void)applicationDidBecomeActive:(NSNotification *)n { Emit(MS_ACTIVE_CHANGED, 0, nil, 1); }
- (void)applicationDidResignActive:(NSNotification *)n { Emit(MS_ACTIVE_CHANGED, 0, nil, 0); }
- (BOOL)applicationShouldHandleReopen:(NSApplication *)a hasVisibleWindows:(BOOL)visible { Emit(MS_REOPEN, 0, nil, visible); return NO; }
- (BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication *)a { return NO; }
- (NSApplicationTerminateReply)applicationShouldTerminate:(NSApplication *)a {
  return Emit(MS_QUIT_REQUESTED, 0, nil, SessionEnding()) == 1 ? NSTerminateNow : NSTerminateCancel;
}
- (BOOL)applicationSupportsSecureRestorableState:(NSApplication *)a { return YES; }
- (void)menuPick:(NSMenuItem *)item { Emit(MS_MENU, 0, item.representedObject, 0); }
- (NSMenu *)applicationDockMenu:(NSApplication *)a {
  NSMenu *menu = [NSMenu new];
  NSMenuItem *item = [menu addItemWithTitle:@"開新視窗" action:@selector(menuPick:) keyEquivalent:@""];
  item.target = self;
  item.representedObject = @"newWindow";
  item = [menu addItemWithTitle:@"新的臨時對話視窗" action:@selector(menuPick:) keyEquivalent:@""];
  item.target = self;
  item.representedObject = @"quickWindow";
  return menu;
}
- (void)userNotificationCenter:(UNUserNotificationCenter *)c willPresentNotification:(UNNotification *)n withCompletionHandler:(void (^)(UNNotificationPresentationOptions))done {
  done(UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList);
}
- (void)userNotificationCenter:(UNUserNotificationCenter *)c didReceiveNotificationResponse:(UNNotificationResponse *)r withCompletionHandler:(void (^)(void))done {
  NSString *key = r.notification.request.identifier;
  MsAsync(^{ Emit(MS_NOTIFICATION_CLICK, 0, key, 0); });
  done();
}
@end

static NSMenuItem *Item(NSMenu *menu, NSString *title, SEL action, NSString *key, NSString *command) {
  NSMenuItem *item = [menu addItemWithTitle:title action:command ? @selector(menuPick:) : action keyEquivalent:key];
  if (command) { item.target = gApp; item.representedObject = command; }
  return item;
}

static void BuildMainMenu(void) {
  NSMenu *bar = [NSMenu new];
  NSMenu *app = [NSMenu new];
  Item(app, [@"關於 " stringByAppendingString:gAppName], @selector(orderFrontStandardAboutPanel:), @"", nil);
  [app addItem:NSMenuItem.separatorItem];
  Item(app, @"設定…", nil, @",", @"settings");
  [app addItem:NSMenuItem.separatorItem];
  Item(app, [@"隱藏 " stringByAppendingString:gAppName], @selector(hide:), @"h", nil);
  Item(app, @"隱藏其他", @selector(hideOtherApplications:), @"h", nil).keyEquivalentModifierMask = NSEventModifierFlagCommand | NSEventModifierFlagOption;
  Item(app, @"顯示全部", @selector(unhideAllApplications:), @"", nil);
  [app addItem:NSMenuItem.separatorItem];
  Item(app, [@"結束 " stringByAppendingString:gAppName], @selector(terminate:), @"q", nil);

  NSMenu *file = [[NSMenu alloc] initWithTitle:@"檔案"];
  Item(file, @"開新視窗", nil, @"N", @"newWindow");
  Item(file, @"新的臨時對話視窗", nil, @"", @"quickWindow");
  Item(file, @"關閉視窗", @selector(performClose:), @"W", nil);

  NSMenu *edit = [[NSMenu alloc] initWithTitle:@"編輯"];
  Item(edit, @"還原", @selector(undo:), @"z", nil);
  Item(edit, @"重做", @selector(redo:), @"Z", nil);
  [edit addItem:NSMenuItem.separatorItem];
  Item(edit, @"剪下", @selector(cut:), @"x", nil);
  Item(edit, @"拷貝", @selector(copy:), @"c", nil);
  Item(edit, @"貼上", @selector(paste:), @"v", nil);
  Item(edit, @"貼上並符合樣式", @selector(pasteAsPlainText:), @"V", nil).keyEquivalentModifierMask = NSEventModifierFlagCommand | NSEventModifierFlagOption | NSEventModifierFlagShift;
  Item(edit, @"全選", @selector(selectAll:), @"a", nil);

  NSMenu *window = [[NSMenu alloc] initWithTitle:@"視窗"];
  Item(window, @"縮到最小", @selector(performMiniaturize:), @"m", nil);
  Item(window, @"縮放", @selector(performZoom:), @"", nil);
  Item(window, @"進入全螢幕", @selector(toggleFullScreen:), @"f", nil).keyEquivalentModifierMask = NSEventModifierFlagCommand | NSEventModifierFlagControl;
  [window addItem:NSMenuItem.separatorItem];
  Item(window, @"全部移到最前面", @selector(arrangeInFront:), @"", nil);

  for (NSMenu *menu in @[ app, file, edit, window ]) {
    NSMenuItem *holder = [bar addItemWithTitle:menu.title ?: @"" action:nil keyEquivalent:@""];
    holder.submenu = menu;
  }
  NSApp.mainMenu = bar;
  NSApp.windowsMenu = window;
}

void ms_init(const char *appName, const char *scheme, MsEventFn onEvent, MsSchemeFn onScheme, MsSchemeCancelFn onCancel) {
  gEvent = onEvent;
  gScheme = onScheme;
  gCancel = onCancel;
  gAppName = Str(appName);
  gSchemeName = Str(scheme);
  gWindows = [NSMutableDictionary dictionary];
  gTasks = [NSMutableDictionary dictionary];
  gSchemeHandler = [MsScheme new];
  [NSApplication sharedApplication];
  gApp = [MsApp new];
  NSApp.delegate = gApp;
  // 背景的代理、同步與計時器不能被 App Nap 拖慢（照樣允許系統睡眠）
  gActivity = [NSProcessInfo.processInfo beginActivityWithOptions:NSActivityUserInitiatedAllowingIdleSystemSleep reason:@"代理與同步在背景執行"];
}

void ms_run(int32_t accessory) {
  [NSApp setActivationPolicy:accessory ? NSApplicationActivationPolicyAccessory : NSApplicationActivationPolicyRegular];
  BuildMainMenu();
  if (NSBundle.mainBundle.bundleIdentifier) UNUserNotificationCenter.currentNotificationCenter.delegate = gApp;
  gRunning = YES;
  [NSApp run];
}
void ms_stop(void) {
  gRunning = NO;
  [NSApp stop:nil];
  // stop: 要等下一個事件才離開迴圈
  [NSApp postEvent:[NSEvent otherEventWithType:NSEventTypeApplicationDefined location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:0 context:nil subtype:0 data1:0 data2:0] atStart:YES];
}
void ms_post(void (*fn)(void *), void *context) {
  @autoreleasepool { MsAsync(^{ fn(context); }); }
}
int32_t ms_is_main_thread(void) { return NSThread.isMainThread; }
int32_t ms_is_dark(void) {
  NSAppearance *a = NSApp ? NSApp.effectiveAppearance : NSAppearance.currentDrawingAppearance;
  return [[a bestMatchFromAppearancesWithNames:@[ NSAppearanceNameAqua, NSAppearanceNameDarkAqua ]] isEqual:NSAppearanceNameDarkAqua];
}
int32_t ms_app_active(void) { return NSApp.isActive; }
void ms_activate(void) { [NSApp activateIgnoringOtherApps:YES]; }
double ms_idle_seconds(void) { return CGEventSourceSecondsSinceLastEventType(kCGEventSourceStateCombinedSessionState, kCGAnyInputEventType); }
void ms_cursor(double *x, double *y) { NSPoint p = NSEvent.mouseLocation; *x = p.x; *y = PrimaryHeight() - p.y; }
char *ms_screens(void) {
  NSMutableArray *list = [NSMutableArray array];
  for (NSScreen *s in NSScreen.screens) {
    NSRect r = FlipFromCocoa(s.visibleFrame);
    [list addObject:@{@"x" : @(r.origin.x), @"y" : @(r.origin.y), @"w" : @(r.size.width), @"h" : @(r.size.height)}];
  }
  return DupJson(list);
}
int32_t ms_escape_down(void) { return CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState, kVK_Escape); }
void ms_dock_badge(const char *text) { NSString *t = Str(text); NSApp.dockTile.badgeLabel = t.length ? t : nil; }
void ms_dock_bounce(int32_t critical) { if (!NSApp.isActive) [NSApp requestUserAttention:critical ? NSCriticalRequest : NSInformationalRequest]; }
int32_t ms_screen_unseen(void) {
  if (Probing()) return 0;
  NSDictionary *s = CFBridgingRelease(CGSessionCopyCurrentDictionary());
  if (!s) return 0;   // 判斷不出來一律當成看得到
  if ([s[@"CGSSessionScreenIsLocked"] boolValue]) return 1;
  if (s[(__bridge NSString *)kCGSessionOnConsoleKey] && ![s[(__bridge NSString *)kCGSessionOnConsoleKey] boolValue]) return 1;
  return CGDisplayIsAsleep(CGMainDisplayID()) ? 1 : 0;
}
void ms_lock_screen(void) {
  void *h = dlopen("/System/Library/PrivateFrameworks/login.framework/Versions/Current/login", RTLD_LAZY);
  int (*lock)(void) = h ? dlsym(h, "SACLockScreenImmediate") : NULL;
  if (lock) lock();
}

// ───────────────────────────── 對話框、剪貼簿、開啟 ─────────────────────────────

int32_t ms_alert(const char *options) {
  NSDictionary *o = Json(options) ?: @{};
  NSAlert *a = [NSAlert new];
  a.messageText = StrOf(o, @"message") ?: gAppName;
  a.informativeText = StrOf(o, @"detail") ?: @"";
  NSString *style = StrOf(o, @"style");
  a.alertStyle = [style isEqual:@"critical"] ? NSAlertStyleCritical : [style isEqual:@"info"] ? NSAlertStyleInformational : NSAlertStyleWarning;
  NSArray *buttons = [o[@"buttons"] isKindOfClass:NSArray.class] ? o[@"buttons"] : @[ @"好" ];
  for (NSString *b in buttons) [a addButtonWithTitle:b];
  [NSApp activateIgnoringOtherApps:YES];
  return (int32_t)([a runModal] - NSAlertFirstButtonReturn);
}

char *ms_file_dialog(const char *options) {
  NSDictionary *o = Json(options) ?: @{};
  NSString *kind = StrOf(o, @"kind");
  NSString *directory = StrOf(o, @"directory");
  NSURL *start = directory.length ? [NSURL fileURLWithPath:directory isDirectory:YES] : nil;
  [NSApp activateIgnoringOtherApps:YES];
  if ([kind isEqual:@"save"]) {
    NSSavePanel *p = [NSSavePanel savePanel];
    p.message = StrOf(o, @"title");
    p.nameFieldStringValue = StrOf(o, @"name") ?: @"";
    if (start) p.directoryURL = start;
    return [p runModal] == NSModalResponseOK && p.URL.path ? DupJson(@[ p.URL.path ]) : NULL;
  }
  NSOpenPanel *p = [NSOpenPanel openPanel];
  BOOL folder = [kind isEqual:@"folder"];
  p.message = StrOf(o, @"title");
  p.canChooseFiles = !folder;
  p.canChooseDirectories = folder;
  p.canCreateDirectories = YES;
  p.allowsMultipleSelection = !folder;
  if (start) p.directoryURL = start;
  if ([p runModal] != NSModalResponseOK) return NULL;
  NSMutableArray *paths = [NSMutableArray array];
  for (NSURL *u in p.URLs) if (u.path) [paths addObject:u.path];
  return DupJson(paths);
}

int32_t ms_copy_text(const char *text) {
  NSPasteboard *p = NSPasteboard.generalPasteboard;
  [p clearContents];
  return [p setString:Str(text) forType:NSPasteboardTypeString];
}
int32_t ms_copy_file(const char *path) {
  NSPasteboard *p = NSPasteboard.generalPasteboard;
  [p clearContents];
  return [p writeObjects:@[ [NSURL fileURLWithPath:Str(path)] ]];
}
int32_t ms_open(const char *target) {
  NSString *t = Str(target);
  NSURL *u = [t hasPrefix:@"/"] ? [NSURL fileURLWithPath:t] : [NSURL URLWithString:t];
  return u && [NSWorkspace.sharedWorkspace openURL:u];
}
void ms_reveal(const char *path) {
  NSString *p = Str(path);
  BOOL directory = NO;
  BOOL exists = [NSFileManager.defaultManager fileExistsAtPath:p isDirectory:&directory];
  if (exists && directory && ![NSWorkspace.sharedWorkspace isFilePackageAtPath:p]) [NSWorkspace.sharedWorkspace openURL:[NSURL fileURLWithPath:p isDirectory:YES]];
  else [NSWorkspace.sharedWorkspace activateFileViewerSelectingURLs:@[ [NSURL fileURLWithPath:p] ]];
}
int32_t ms_open_terminal(const char *commandFile) {
  NSURL *terminal = [NSWorkspace.sharedWorkspace URLForApplicationWithBundleIdentifier:@"com.apple.Terminal"];
  if (!terminal) return 0;
  [NSWorkspace.sharedWorkspace openURLs:@[ [NSURL fileURLWithPath:Str(commandFile)] ] withApplicationAtURL:terminal configuration:NSWorkspaceOpenConfiguration.configuration completionHandler:nil];
  return 1;
}

// ───────────────────────────── 通知 ─────────────────────────────

void ms_notify(const char *id_, const char *title, const char *body) {
  if (!NSBundle.mainBundle.bundleIdentifier) return;   // 不是從 app 包執行：系統不收
  NSString *key = Str(id_), *t = Str(title), *b = Str(body);
  UNUserNotificationCenter *c = UNUserNotificationCenter.currentNotificationCenter;
  [c requestAuthorizationWithOptions:UNAuthorizationOptionAlert | UNAuthorizationOptionBadge | UNAuthorizationOptionSound completionHandler:^(BOOL granted, NSError *e) {
    if (!granted) return;
    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    content.title = t;
    content.body = b;
    [c addNotificationRequest:[UNNotificationRequest requestWithIdentifier:key content:content trigger:nil] withCompletionHandler:nil];
  }];
}
