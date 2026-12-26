// 遠端桌面：被別台看時的擷取（ScreenCaptureKit）、游標、滑鼠鍵盤注入與提示列（介面見 MacShell.h）。
// 擷取要「螢幕錄製」權限、注入要「輔助使用」權限：都由使用者在系統設定裡允許。
#import "MacShell.h"
#import <Cocoa/Cocoa.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreVideo/CoreVideo.h>
#import <IOKit/pwr_mgt/IOPMLib.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#include <pthread.h>

int32_t ms_desk_permissions(int32_t request) {
  BOOL screen = CGPreflightScreenCaptureAccess();
  if (!screen && request) screen = CGRequestScreenCaptureAccess();
  BOOL input = AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef) @{(__bridge NSString *)kAXTrustedCheckOptionPrompt : @(request != 0)});
  return (screen ? 1 : 0) | (input ? 2 : 0);
}

char *ms_desk_screens(void) {
  NSMutableArray *list = [NSMutableArray array];
  CGFloat height = NSMaxY(NSScreen.screens.firstObject.frame);
  for (NSScreen *s in NSScreen.screens) {
    NSRect f = s.frame;
    [list addObject:@{
      @"id" : s.deviceDescription[@"NSScreenNumber"], @"x" : @(f.origin.x), @"y" : @(height - NSMaxY(f)), @"w" : @(f.size.width), @"h" : @(f.size.height),
      @"primary" : @(s == NSScreen.screens.firstObject), @"name" : s.localizedName ?: @""
    }];
  }
  NSData *d = [NSJSONSerialization dataWithJSONObject:list options:0 error:nil];
  char *out = malloc(d.length + 1);
  memcpy(out, d.bytes, d.length);
  out[d.length] = 0;
  return out;
}

@interface MsCapture : NSObject <SCStreamOutput, SCStreamDelegate>
@property(strong) SCStream *stream;
@end
static pthread_mutex_t gLock = PTHREAD_MUTEX_INITIALIZER;
static CVPixelBufferRef gFrame;
static BOOL gFresh, gFailed;
static MsCapture *gCapture;
static dispatch_queue_t gQueue;

@implementation MsCapture
- (void)stream:(SCStream *)s didOutputSampleBuffer:(CMSampleBufferRef)b ofType:(SCStreamOutputType)t {
  CVPixelBufferRef p = CMSampleBufferGetImageBuffer(b);
  if (!p) return;   // 沒有變化的影格不帶畫面
  pthread_mutex_lock(&gLock);
  if (gFrame) CVPixelBufferRelease(gFrame);
  gFrame = CVPixelBufferRetain(p);
  gFresh = YES;
  pthread_mutex_unlock(&gLock);
}
- (void)stream:(SCStream *)s didStopWithError:(NSError *)e {
  pthread_mutex_lock(&gLock);
  gFailed = YES;
  pthread_mutex_unlock(&gLock);
}
@end

void ms_desk_stop(void) {
  MsCapture *c = gCapture;
  gCapture = nil;
  [c.stream stopCaptureWithCompletionHandler:nil];
  pthread_mutex_lock(&gLock);
  if (gFrame) CVPixelBufferRelease(gFrame);
  gFrame = NULL;
  gFresh = gFailed = NO;
  pthread_mutex_unlock(&gLock);
}

int32_t ms_desk_start(uint32_t displayId, int32_t width, int32_t height) {
  @autoreleasepool {
    ms_desk_stop();
    if (!CGPreflightScreenCaptureAccess()) return 0;
    if (!gQueue) gQueue = dispatch_queue_create("desk", DISPATCH_QUEUE_SERIAL);
    __block SCDisplay *display = nil;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES completionHandler:^(SCShareableContent *content, NSError *e) {
      for (SCDisplay *d in content.displays) if (d.displayID == displayId) display = d;
      if (!display) display = content.displays.firstObject;
      dispatch_semaphore_signal(done);
    }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 5 * NSEC_PER_SEC)) != 0 || !display) return 0;
    SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display excludingWindows:@[]];
    SCStreamConfiguration *cfg = [SCStreamConfiguration new];
    cfg.width = width;
    cfg.height = height;
    cfg.pixelFormat = kCVPixelFormatType_32BGRA;
    cfg.minimumFrameInterval = CMTimeMake(1, 30);
    cfg.showsCursor = NO;   // 游標另外送，看的一方疊上去
    cfg.queueDepth = 3;
    MsCapture *c = [MsCapture new];
    c.stream = [[SCStream alloc] initWithFilter:filter configuration:cfg delegate:c];
    if (![c.stream addStreamOutput:c type:SCStreamOutputTypeScreen sampleHandlerQueue:gQueue error:nil]) return 0;
    __block BOOL ok = NO;
    dispatch_semaphore_t started = dispatch_semaphore_create(0);
    [c.stream startCaptureWithCompletionHandler:^(NSError *e) { ok = e == nil; dispatch_semaphore_signal(started); }];
    if (dispatch_semaphore_wait(started, dispatch_time(DISPATCH_TIME_NOW, 5 * NSEC_PER_SEC)) != 0 || !ok) return 0;
    gCapture = c;
    return 1;
  }
}

int32_t ms_desk_frame(void *bgra, int32_t width, int32_t height, int32_t force) {
  pthread_mutex_lock(&gLock);
  int32_t result = gFailed || !gCapture ? -1 : 0;
  if (result == 0 && gFrame && (gFresh || force) && (int32_t)CVPixelBufferGetWidth(gFrame) == width && (int32_t)CVPixelBufferGetHeight(gFrame) == height) {
    CVPixelBufferLockBaseAddress(gFrame, kCVPixelBufferLock_ReadOnly);
    const uint8_t *from = CVPixelBufferGetBaseAddress(gFrame);
    size_t stride = CVPixelBufferGetBytesPerRow(gFrame);
    for (int32_t y = 0; y < height; y++) memcpy((uint8_t *)bgra + (size_t)y * width * 4, from + (size_t)y * stride, (size_t)width * 4);
    CVPixelBufferUnlockBaseAddress(gFrame, kCVPixelBufferLock_ReadOnly);
    gFresh = NO;
    result = 1;
  }
  pthread_mutex_unlock(&gLock);
  return result;
}

int32_t ms_desk_cursor(double *x, double *y, int64_t *shape) {
  @autoreleasepool {
    CGEventRef e = CGEventCreate(NULL);
    CGPoint p = CGEventGetLocation(e);
    CFRelease(e);
    *x = p.x;
    *y = p.y;
    // 形狀以內容認（每次讀到的都是新的物件）
    NSCursor *c = NSCursor.currentSystemCursor;
    NSData *d = c.image.TIFFRepresentation;
    *shape = d ? (int64_t)(d.hash ^ (NSUInteger)(c.hotSpot.x * 31 + c.hotSpot.y)) & 0x1FFFFFFFFFFFFF : 0;
    return d != nil;
  }
}
void *ms_desk_cursor_image(double *hotX, double *hotY, int32_t *width, int32_t *height, int64_t *length) {
  @autoreleasepool {
    *length = 0;
    NSCursor *c = NSCursor.currentSystemCursor;
    if (!c) return NULL;
    NSRect r = NSMakeRect(0, 0, c.image.size.width, c.image.size.height);
    CGImageRef image = [c.image CGImageForProposedRect:&r context:nil hints:nil];
    NSBitmapImageRep *rep = image ? [[NSBitmapImageRep alloc] initWithCGImage:image] : nil;
    rep.size = c.image.size;
    NSData *png = [rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}];
    if (!png.length) return NULL;
    *hotX = c.hotSpot.x;
    *hotY = c.hotSpot.y;
    *width = (int32_t)c.image.size.width;
    *height = (int32_t)c.image.size.height;
    void *out = malloc(png.length);
    memcpy(out, png.bytes, png.length);
    *length = (int64_t)png.length;
    return out;
  }
}

/// kind：0 移動、1 按下、2 放開、3 滾輪；按著鍵移動時是拖曳
void ms_desk_mouse(int32_t kind, double x, double y, int32_t button, int32_t clicks, double dx, double dy) {
  CGEventRef e = NULL;
  CGPoint p = CGPointMake(x, y);
  CGMouseButton b = button == 2 ? kCGMouseButtonRight : button == 1 ? kCGMouseButtonCenter : kCGMouseButtonLeft;
  if (kind == 3) {
    e = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitPixel, 2, (int32_t)dy, (int32_t)dx);
  } else {
    CGEventType t = kind == 1 ? (b == kCGMouseButtonLeft ? kCGEventLeftMouseDown : b == kCGMouseButtonRight ? kCGEventRightMouseDown : kCGEventOtherMouseDown)
                    : kind == 2 ? (b == kCGMouseButtonLeft ? kCGEventLeftMouseUp : b == kCGMouseButtonRight ? kCGEventRightMouseUp : kCGEventOtherMouseUp)
                    : button < 0 ? kCGEventMouseMoved
                    : b == kCGMouseButtonLeft ? kCGEventLeftMouseDragged : b == kCGMouseButtonRight ? kCGEventRightMouseDragged : kCGEventOtherMouseDragged;
    e = CGEventCreateMouseEvent(NULL, t, p, b);
    if (e && clicks > 0) CGEventSetIntegerValueField(e, kCGMouseEventClickState, clicks);
  }
  if (e) { CGEventPost(kCGHIDEventTap, e); CFRelease(e); }
}
void ms_desk_key(uint16_t keyCode, int32_t down, uint64_t flags) {
  CGEventRef e = CGEventCreateKeyboardEvent(NULL, keyCode, down != 0);
  if (!e) return;
  CGEventSetFlags(e, (CGEventFlags)flags);
  CGEventPost(kCGHIDEventTap, e);
  CFRelease(e);
}
void ms_desk_text(const char *utf8) {
  NSString *s = [NSString stringWithUTF8String:utf8];
  // 一次最多 20 個 UTF-16 單位，不切開代理對
  for (NSUInteger i = 0; i < s.length;) {
    NSRange r = [s rangeOfComposedCharacterSequencesForRange:NSMakeRange(i, MIN((NSUInteger)16, s.length - i))];
    unichar buffer[64];
    NSUInteger n = MIN(r.length, (NSUInteger)64);
    [s getCharacters:buffer range:NSMakeRange(r.location, n)];
    for (int down = 1; down >= 0; down--) {
      CGEventRef e = CGEventCreateKeyboardEvent(NULL, 0, down);
      CGEventSetFlags(e, 0);
      CGEventKeyboardSetUnicodeString(e, n, buffer);
      CGEventPost(kCGHIDEventTap, e);
      CFRelease(e);
    }
    i = NSMaxRange(r);
  }
}
void ms_desk_wake(void) {
  IOPMAssertionID id_ = 0;
  IOPMAssertionDeclareUserActivity(CFSTR("remote desktop"), kIOPMUserActiveLocal, &id_);
}

// ───────────────────────────── 提示列 ─────────────────────────────

@interface MsBanner : NSPanel
@property void (*disconnect)(void *);
@property void *context;
@end
@implementation MsBanner
- (void)stop:(id)sender { if (self.disconnect) self.disconnect(self.context); }
@end
static MsBanner *gBanner;

void ms_desk_banner(const char *text, void (*disconnect)(void *), void *context) {
  [gBanner orderOut:nil];
  gBanner = nil;
  if (!text) return;
  NSTextField *label = [NSTextField labelWithString:[NSString stringWithUTF8String:text] ?: @""];
  label.textColor = NSColor.whiteColor;
  label.font = [NSFont systemFontOfSize:12 weight:NSFontWeightMedium];
  [label sizeToFit];
  CGFloat w = label.frame.size.width + 120, h = 32;
  NSRect area = NSScreen.screens.firstObject.visibleFrame;
  MsBanner *b = [[MsBanner alloc] initWithContentRect:NSMakeRect(NSMidX(area) - w / 2, NSMaxY(area) - h - 4, w, h) styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel
                                              backing:NSBackingStoreBuffered defer:NO];
  b.level = NSStatusWindowLevel;
  b.opaque = NO;
  b.backgroundColor = NSColor.clearColor;
  b.sharingType = NSWindowSharingNone;   // 不出現在傳出去的畫面
  b.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorFullScreenAuxiliary;
  b.disconnect = disconnect;
  b.context = context;
  NSView *v = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, w, h)];
  v.wantsLayer = YES;
  v.layer.backgroundColor = [NSColor colorWithSRGBRed:0.75 green:0.22 blue:0.17 alpha:0.96].CGColor;
  v.layer.cornerRadius = 8;
  label.frame = NSMakeRect(14, (h - label.frame.size.height) / 2, label.frame.size.width, label.frame.size.height);
  NSButton *stop = [NSButton buttonWithTitle:@"中斷連線" target:b action:@selector(stop:)];
  stop.controlSize = NSControlSizeSmall;
  stop.font = [NSFont systemFontOfSize:11];
  stop.frame = NSMakeRect(w - 92, 5, 82, 22);
  [v addSubview:label];
  [v addSubview:stop];
  b.contentView = v;
  [b orderFrontRegardless];
  gBanner = b;
}
