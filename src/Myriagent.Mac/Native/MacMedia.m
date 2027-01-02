// 圖片、縮圖、語音、音量、顯示卡（介面見 MacShell.h）。圖片的函式可以在任何執行緒呼叫。
#import "MacShell.h"
#import <Cocoa/Cocoa.h>
#import <AVFoundation/AVFoundation.h>
#import <AudioToolbox/AudioToolbox.h>
#import <CoreAudio/CoreAudio.h>
#import <IOKit/IOKitLib.h>
#import <ImageIO/ImageIO.h>
#import <QuickLookThumbnailing/QuickLookThumbnailing.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>

static void *DupData(NSData *d, int64_t *length) {
  if (!d.length) return NULL;
  void *out = malloc(d.length);
  memcpy(out, d.bytes, d.length);
  *length = (int64_t)d.length;
  return out;
}

static NSData *Encode(CGImageRef image, UTType *type, double quality) {
  NSMutableData *data = [NSMutableData data];
  CGImageDestinationRef d = CGImageDestinationCreateWithData((__bridge CFMutableDataRef)data, (__bridge CFStringRef)type.identifier, 1, NULL);
  if (!d) return nil;
  CGImageDestinationAddImage(d, image, (__bridge CFDictionaryRef) @{(__bridge NSString *)kCGImageDestinationLossyCompressionQuality : @(quality)});
  BOOL ok = CGImageDestinationFinalize(d);
  CFRelease(d);
  return ok ? data : nil;
}

void *ms_thumbnail(const char *path, int32_t size, int64_t *length) {
  @autoreleasepool {
    *length = 0;
    NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path] ?: @""];
    QLThumbnailGenerationRequest *r = [[QLThumbnailGenerationRequest alloc] initWithFileAtURL:url size:CGSizeMake(size, size) scale:1
                                                                       representationTypes:QLThumbnailGenerationRequestRepresentationTypeThumbnail];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block NSData *png = nil;
    [QLThumbnailGenerator.sharedGenerator generateBestRepresentationForRequest:r completionHandler:^(QLThumbnailRepresentation *t, NSError *e) {
      if (t.CGImage) png = Encode(t.CGImage, UTTypePNG, 1);
      dispatch_semaphore_signal(done);
    }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 15 * NSEC_PER_SEC)) != 0) {
      [QLThumbnailGenerator.sharedGenerator cancelRequest:r];
      return NULL;
    }
    return DupData(png, length);
  }
}

int32_t ms_image_info(const char *path, int32_t *width, int32_t *height, int32_t *orientation) {
  @autoreleasepool {
    CGImageSourceRef s = CGImageSourceCreateWithURL((__bridge CFURLRef)[NSURL fileURLWithPath:[NSString stringWithUTF8String:path] ?: @""], NULL);
    if (!s) return 0;
    NSDictionary *p = CGImageSourceGetCount(s) ? CFBridgingRelease(CGImageSourceCopyPropertiesAtIndex(s, 0, NULL)) : nil;
    CFRelease(s);
    *width = [p[(__bridge NSString *)kCGImagePropertyPixelWidth] intValue];
    *height = [p[(__bridge NSString *)kCGImagePropertyPixelHeight] intValue];
    id o = p[(__bridge NSString *)kCGImagePropertyOrientation];
    *orientation = o ? [o intValue] : 1;
    return *width > 0 && *height > 0;
  }
}

int32_t ms_image_convert(const char *path, const char *target, int32_t maxEdge, double quality) {
  @autoreleasepool {
    CGImageSourceRef s = CGImageSourceCreateWithURL((__bridge CFURLRef)[NSURL fileURLWithPath:[NSString stringWithUTF8String:path] ?: @""], NULL);
    if (!s) return 0;
    if (maxEdge <= 0) {
      // 只確認整張解得開：完整解碼一次，資料損毀的圖這裡就看得出來
      CGImageRef full = CGImageSourceCreateImageAtIndex(s, 0, (__bridge CFDictionaryRef) @{(__bridge NSString *)kCGImageSourceShouldCacheImmediately : @YES});
      BOOL ok = full != NULL && CGImageSourceGetStatusAtIndex(s, 0) == kCGImageStatusComplete;
      if (full) CGImageRelease(full);
      CFRelease(s);
      return ok;
    }
    CGImageRef image = CGImageSourceCreateThumbnailAtIndex(s, 0, (__bridge CFDictionaryRef) @{
      (__bridge NSString *)kCGImageSourceCreateThumbnailFromImageAlways : @YES,
      (__bridge NSString *)kCGImageSourceCreateThumbnailWithTransform : @YES,   // 依 EXIF 轉正
      (__bridge NSString *)kCGImageSourceThumbnailMaxPixelSize : @(maxEdge),
    });
    CFRelease(s);
    if (!image) return 0;
    size_t w = CGImageGetWidth(image), h = CGImageGetHeight(image);
    CGColorSpaceRef rgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGContextRef c = CGBitmapContextCreate(NULL, w, h, 8, 0, rgb, (CGBitmapInfo)kCGImageAlphaNoneSkipLast);
    CGColorSpaceRelease(rgb);
    BOOL ok = NO;
    if (c) {
      CGContextSetRGBFillColor(c, 1, 1, 1, 1);   // 透明背景存 JPEG 會變黑，先鋪白
      CGContextFillRect(c, CGRectMake(0, 0, w, h));
      CGContextSetInterpolationQuality(c, kCGInterpolationHigh);
      CGContextDrawImage(c, CGRectMake(0, 0, w, h), image);
      CGImageRef flat = CGBitmapContextCreateImage(c);
      NSData *jpeg = flat ? Encode(flat, UTTypeJPEG, quality) : nil;
      ok = jpeg && [jpeg writeToFile:[NSString stringWithUTF8String:target] atomically:YES];
      if (flat) CGImageRelease(flat);
      CGContextRelease(c);
    }
    CGImageRelease(image);
    return ok;
  }
}

void *ms_image_web(const char *path, const void *data, int64_t dataLength, int32_t maxEdge, int64_t maxPixels, int32_t keepPng, double quality, int64_t *length) {
  @autoreleasepool {
    *length = 0;
    CGImageSourceRef s = data ? CGImageSourceCreateWithData((__bridge CFDataRef)[NSData dataWithBytes:data length:(NSUInteger)dataLength], NULL)
                              : CGImageSourceCreateWithURL((__bridge CFURLRef)[NSURL fileURLWithPath:[NSString stringWithUTF8String:path] ?: @""], NULL);
    if (!s) return NULL;
    NSDictionary *p = CGImageSourceGetCount(s) ? CFBridgingRelease(CGImageSourceCopyPropertiesAtIndex(s, 0, NULL)) : nil;
    int64_t pw = [p[(__bridge NSString *)kCGImagePropertyPixelWidth] longLongValue], ph = [p[(__bridge NSString *)kCGImagePropertyPixelHeight] longLongValue];
    BOOL cmyk = [p[(__bridge NSString *)kCGImagePropertyColorModel] isEqual:(__bridge NSString *)kCGImagePropertyColorModelCMYK];
    BOOL isJpeg = [(__bridge NSString *)CGImageSourceGetType(s) isEqual:UTTypeJPEG.identifier];
    if (pw <= 0 || ph <= 0 || pw * ph > maxPixels || cmyk) {
      CFRelease(s);
      return NULL;
    }
    CGImageRef image = CGImageSourceCreateThumbnailAtIndex(s, 0, (__bridge CFDictionaryRef) @{
      (__bridge NSString *)kCGImageSourceCreateThumbnailFromImageAlways : @YES,
      (__bridge NSString *)kCGImageSourceCreateThumbnailWithTransform : @YES,   // 依 EXIF 轉正
      (__bridge NSString *)kCGImageSourceThumbnailMaxPixelSize : @(maxEdge > 0 ? (int64_t)maxEdge : MAX(pw, ph)),
    });
    CFRelease(s);
    if (!image) return NULL;
    size_t w = CGImageGetWidth(image), h = CGImageGetHeight(image);
    CGColorSpaceRef rgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGContextRef c = CGBitmapContextCreate(NULL, w, h, 8, w * 4, rgb, (CGBitmapInfo)kCGImageAlphaPremultipliedLast);
    CGColorSpaceRelease(rgb);
    NSData *best = nil;
    if (c) {
      CGContextSetInterpolationQuality(c, kCGInterpolationHigh);
      CGContextSetBlendMode(c, kCGBlendModeCopy);
      CGContextDrawImage(c, CGRectMake(0, 0, w, h), image);
      const uint8_t *px = CGBitmapContextGetData(c);
      // 最外面兩圈不看：縮圖的來源四周常有一圈淡淡的半透明（同 WebImages 的 HasTransparency）；很窄的圖整張都看
      size_t edge = MIN(w, h) > 8 ? 2 : 0;
      BOOL clear = NO;
      for (size_t y = edge; y < h - edge && !clear; y++)
        for (size_t x = edge; x < w - edge; x++)
          if (px[(y * w + x) * 4 + 3] < 250) { clear = YES; break; }
      CGImageRef flat = CGBitmapContextCreateImage(c);
      if (flat) {
        NSData *png = isJpeg ? nil : Encode(flat, UTTypePNG, 1);
        if (png && (clear || png.length <= (NSUInteger)keepPng)) {
          best = png;
        } else {
          NSData *jpeg = Encode(flat, UTTypeJPEG, quality);
          best = png && (!jpeg || png.length <= jpeg.length) ? png : jpeg;
        }
        CGImageRelease(flat);
      }
      CGContextRelease(c);
    }
    CGImageRelease(image);
    return DupData(best, length);
  }
}

void *ms_jpeg(const void *bgra, int32_t stride, int32_t x, int32_t y, int32_t w, int32_t h, double quality, int64_t *length) {
  @autoreleasepool {
    *length = 0;
    CGColorSpaceRef rgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGDataProviderRef p = CGDataProviderCreateWithData(NULL, (const uint8_t *)bgra + (size_t)y * stride + (size_t)x * 4, (size_t)(h - 1) * stride + (size_t)w * 4, NULL);
    CGImageRef image = CGImageCreate(w, h, 8, 32, stride, rgb, (CGBitmapInfo)kCGBitmapByteOrder32Little | (CGBitmapInfo)kCGImageAlphaNoneSkipFirst, p, NULL, false, kCGRenderingIntentDefault);
    NSData *jpeg = image ? Encode(image, UTTypeJPEG, quality) : nil;
    if (image) CGImageRelease(image);
    CGDataProviderRelease(p);
    CGColorSpaceRelease(rgb);
    return DupData(jpeg, length);
  }
}

// ───────────────────────────── 語音 ─────────────────────────────

typedef void (*SpeechFn)(void *);
@interface MsSpeaker : NSObject <AVSpeechSynthesizerDelegate>
@property(strong) AVSpeechSynthesizer *synth;
@property SpeechFn started;
@property SpeechFn finished;
@property void *context;
@end
static MsSpeaker *gSpeaker;

@implementation MsSpeaker
- (void)done {
  SpeechFn f = self.finished;
  void *c = self.context;
  self.finished = NULL;
  self.started = NULL;
  if (f) f(c);
}
- (void)speechSynthesizer:(AVSpeechSynthesizer *)s didStartSpeechUtterance:(AVSpeechUtterance *)u {
  MsAsync(^{ SpeechFn f = self.started; self.started = NULL; if (f) f(self.context); });
}
- (void)speechSynthesizer:(AVSpeechSynthesizer *)s didFinishSpeechUtterance:(AVSpeechUtterance *)u { MsAsync(^{ [self done]; }); }
- (void)speechSynthesizer:(AVSpeechSynthesizer *)s didCancelSpeechUtterance:(AVSpeechUtterance *)u { MsAsync(^{ [self done]; }); }
@end

static AVSpeechSynthesisVoice *Voice(void) {
  AVSpeechSynthesisVoice *best = nil;
  for (AVSpeechSynthesisVoice *v in AVSpeechSynthesisVoice.speechVoices)
    if ([v.language isEqual:@"zh-TW"] && (!best || v.quality > best.quality)) best = v;
  return best ?: [AVSpeechSynthesisVoice voiceWithLanguage:@"zh-TW"];
}

void ms_speak(const char *text, double rate, double semitones, SpeechFn started, SpeechFn finished, void *context) {
  if (!gSpeaker) {
    gSpeaker = [MsSpeaker new];
    gSpeaker.synth = [AVSpeechSynthesizer new];
    gSpeaker.synth.delegate = gSpeaker;
  }
  AVSpeechUtterance *u = [AVSpeechUtterance speechUtteranceWithString:[NSString stringWithUTF8String:text] ?: @""];
  u.voice = Voice();
  // 0.5 是一般速度；倍速大致照比例，上限由系統夾住
  u.rate = (float)MAX(AVSpeechUtteranceMinimumSpeechRate, MIN(AVSpeechUtteranceMaximumSpeechRate, AVSpeechUtteranceDefaultSpeechRate * (0.6 + 0.4 * rate)));
  u.pitchMultiplier = (float)MAX(0.5, MIN(2.0, pow(2, semitones / 12)));
  gSpeaker.started = started;
  gSpeaker.finished = finished;
  gSpeaker.context = context;
  [gSpeaker.synth speakUtterance:u];
}
void ms_speak_stop(void) { [gSpeaker.synth stopSpeakingAtBoundary:AVSpeechBoundaryImmediate]; }

// ───────────────────────────── 音量 ─────────────────────────────

static AudioObjectID OutputDevice(void) {
  AudioObjectID device = kAudioObjectUnknown;
  UInt32 size = sizeof device;
  AudioObjectPropertyAddress a = {kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
  AudioObjectGetPropertyData(kAudioObjectSystemObject, &a, 0, NULL, &size, &device);
  return device;
}
static const AudioObjectPropertyAddress kVolume = {kAudioHardwareServiceDeviceProperty_VirtualMainVolume, kAudioDevicePropertyScopeOutput, kAudioObjectPropertyElementMain};
static const AudioObjectPropertyAddress kMute = {kAudioDevicePropertyMute, kAudioDevicePropertyScopeOutput, kAudioObjectPropertyElementMain};

int32_t ms_audio_get(double *volume, int32_t *muted) {
  AudioObjectID d = OutputDevice();
  Float32 v = 0;
  UInt32 size = sizeof v, m = 0;
  if (d == kAudioObjectUnknown || AudioObjectGetPropertyData(d, &kVolume, 0, NULL, &size, &v) != noErr) return 0;
  size = sizeof m;
  AudioObjectGetPropertyData(d, &kMute, 0, NULL, &size, &m);
  *volume = v;
  *muted = m != 0;
  return 1;
}
int32_t ms_audio_set(double volume, int32_t muted) {
  AudioObjectID d = OutputDevice();
  if (d == kAudioObjectUnknown) return 0;
  if (volume >= 0) {
    Float32 v = (Float32)MIN(1, volume);
    if (AudioObjectSetPropertyData(d, &kVolume, 0, NULL, sizeof v, &v) != noErr) return 0;
  }
  if (muted >= 0) {
    UInt32 m = muted ? 1 : 0;
    AudioObjectSetPropertyData(d, &kMute, 0, NULL, sizeof m, &m);
  }
  return 1;
}

// ───────────────────────────── 顯示卡 ─────────────────────────────

char *ms_gpus(void) {
  @autoreleasepool {
    NSMutableArray *list = [NSMutableArray array];
    io_iterator_t it = 0;
    if (IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching("IOAccelerator"), &it) == KERN_SUCCESS) {
      io_object_t o;
      while ((o = IOIteratorNext(it))) {
        CFMutableDictionaryRef raw = NULL;
        if (IORegistryEntryCreateCFProperties(o, &raw, kCFAllocatorDefault, 0) == KERN_SUCCESS) {
          NSDictionary *p = CFBridgingRelease(raw);
          NSDictionary *perf = p[@"PerformanceStatistics"];
          id model = p[@"model"];
          NSString *name = [model isKindOfClass:NSData.class] ? [[NSString alloc] initWithData:model encoding:NSUTF8StringEncoding] : model;
          id load = perf[@"Device Utilization %"];
          if (load) [list addObject:@{@"name" : [name stringByTrimmingCharactersInSet:NSCharacterSet.controlCharacterSet] ?: @"GPU", @"load" : load, @"used" : perf[@"In use system memory"] ?: @0}];
        }
        IOObjectRelease(o);
      }
      IOObjectRelease(it);
    }
    NSData *d = [NSJSONSerialization dataWithJSONObject:list options:0 error:nil];
    char *out = malloc(d.length + 1);
    memcpy(out, d.bytes, d.length);
    out[d.length] = 0;
    return out;
  }
}
