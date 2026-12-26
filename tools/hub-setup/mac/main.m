// Hub 的 Mac 安裝程式：一個視窗填網域、按「安裝」，由系統問一次管理者密碼，之後以管理者身分執行套件裡的 MyriagentHubUpdater install。
// 已經裝過就換成這一版（設定與資料都留著），也可以從這裡移除。Windows 的在上一層資料夾，文字與流程兩邊一致。
//
// 以管理者身分執行的部分（kInstall）整段寫在這支程式裡，不從檔案讀：app 包放在使用者寫得到的地方，其他程式改得到裡面的檔。
// 套件先複製到只有管理者進得去的資料夾、核對編譯時記下的雜湊，才解開執行；之後更新程式再驗一次發佈金鑰的簽章。
//
// 沒有畫面的安裝：sudo "Install Myriagent Hub.app/Contents/MacOS/MyriagentHubSetup" --quiet --domain hub.example.com [--email you@example.com]

#import <Cocoa/Cocoa.h>
#include <unistd.h>

#ifndef PACKAGE_SHA256
#error 建置時要給 -DPACKAGE_SHA256（套件 zip 的雜湊；package-hub-setup.sh）
#endif
#define TEXT_(x) @#x
#define TEXT(x) TEXT_(x)

static NSString *const kInstallRoot = @"/usr/local/myriagenthub";
static NSString *const kDataRoot = @"/Library/Application Support/MyriagentHub";

/// 一律以結束碼 0 結束、最後一行印出真正的結束碼：不然 osascript 只給錯誤訊息、拿不到輸出
static NSString *const kInstall =
    @"exec 2>&1\n"
     "work=$(/usr/bin/mktemp -d /private/var/root/MyriagentHubSetup.XXXXXX) || { echo '@done fail 建立不了暫存資料夾。'; echo exit=1; exit 0; }\n"
     "trap '/bin/rm -rf \"$work\"' EXIT\n"
     "/bin/mkdir \"$work/package\" && /bin/cp \"$SOURCE\"/* \"$work/package/\" && /usr/bin/xattr -c \"$work/package/\"*\n"
     "zip=$(/bin/ls \"$work/package/\"*.zip)\n"
     "if [ \"$(/usr/bin/shasum -a 256 < \"$zip\" | /usr/bin/cut -c1-64)\" != \"$SHA256\" ]; then echo '@done fail 安裝程式內含的檔案不完整，請重新下載。'; echo exit=1; exit 0; fi\n"
     "/usr/bin/unzip -q \"$zip\" -d \"$work/run\" && /bin/chmod 755 \"$work/run/MyriagentHubUpdater\" || { echo '@done fail 解不開安裝程式內含的檔案（磁碟空間不夠？）。'; echo exit=1; exit 0; }\n"
     "cd \"$work\" && ./run/MyriagentHubUpdater install --from \"$work/package\" --domain \"$DOMAIN\" --email \"$EMAIL\"\n"
     "echo \"exit=$?\"\n";

static NSString *const kUninstall =
    @"exec 2>&1\n"
     "/usr/local/myriagenthub/current/MyriagentHubUpdater uninstall\n"
     "echo \"exit=$?\"\n";

static NSString *Quoted(NSString *value)
{
    return [NSString stringWithFormat:@"'%@'", [value stringByReplacingOccurrencesOfString:@"'" withString:@"'\\''"]];
}

static NSString *Trimmed(NSString *value)
{
    return [value stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
}

/// 執行一次的結果
@interface Outcome : NSObject
@property BOOL ok, cancelled;
@property(copy) NSString *message, *user, *password, *url;
@property(copy) NSArray<NSString *> *details;
@end

@implementation Outcome

+ (Outcome *)failed:(NSString *)message
{
    Outcome *outcome = [Outcome new];
    outcome.message = message;
    return outcome;
}

+ (Outcome *)fromOutput:(NSString *)output
{
    Outcome *outcome = [Outcome new];
    NSMutableArray *details = [NSMutableArray new];
    int code = 1;
    for (NSString *raw in [output componentsSeparatedByCharactersInSet:NSCharacterSet.newlineCharacterSet])
    {
        NSString *line = Trimmed(raw);
        if ([line hasPrefix:@"@done "])
        {
            NSRange first = [line rangeOfString:@" " options:0 range:NSMakeRange(6, line.length - 6)];
            outcome.message = first.location == NSNotFound ? @"" : [line substringFromIndex:NSMaxRange(first)];
        }
        else if ([line hasPrefix:@"@url "])
            outcome.url = [line substringFromIndex:5];
        else if ([line hasPrefix:@"@login "])
        {
            NSArray<NSString *> *parts = [[line substringFromIndex:7] componentsSeparatedByString:@" "];
            if (parts.count == 2)
            {
                outcome.user = parts[0];
                outcome.password = parts[1];
            }
        }
        else if ([line hasPrefix:@"exit="])
            code = [line substringFromIndex:5].intValue;
        else if (line.length > 0 && ![line hasPrefix:@"@"])
            [details addObject:line];
    }
    outcome.ok = code == 0;
    outcome.details = details;
    if (outcome.message.length == 0)
        outcome.message = outcome.ok ? @"完成。" : [NSString stringWithFormat:@"沒有完成（結束碼 %d）。", code];
    return outcome;
}

@end

/// 以管理者身分執行一段指令，等它做完。系統會跳出輸入密碼的視窗（已經是 root 時不會）
static Outcome *RunElevated(NSString *script, NSString *prompt)
{
    NSTask *task = [NSTask new];
    task.executableURL = [NSURL fileURLWithPath:@"/usr/bin/osascript"];
    task.arguments = @[
        @"-e", @"on run argv",
        @"-e", @"do shell script (item 1 of argv) with prompt (item 2 of argv) with administrator privileges without altering line endings",
        @"-e", @"end run",
        script, prompt,
    ];
    NSPipe *output = [NSPipe pipe], *errors = [NSPipe pipe];
    task.standardOutput = output;
    task.standardError = errors;
    task.standardInput = NSFileHandle.fileHandleWithNullDevice;
    NSError *error = nil;
    if (![task launchAndReturnError:&error])
        return [Outcome failed:[@"無法啟動安裝：" stringByAppendingString:error.localizedDescription ?: @""]];
    // 錯誤只有短短一行，不會把管線塞滿：先讀完輸出再讀它
    NSData *text = [output.fileHandleForReading readDataToEndOfFile];
    NSString *problem = [[NSString alloc] initWithData:[errors.fileHandleForReading readDataToEndOfFile] encoding:NSUTF8StringEncoding] ?: @"";
    [task waitUntilExit];
    if (task.terminationStatus != 0)
    {
        Outcome *outcome = [Outcome failed:[@"沒有取得管理者權限：" stringByAppendingString:Trimmed(problem)]];
        outcome.cancelled = [problem containsString:@"-128"];
        return outcome;
    }
    return [Outcome fromOutput:[[NSString alloc] initWithData:text encoding:NSUTF8StringEncoding] ?: @""];
}

/// 套件先由 app 自己複製到使用者的暫存資料夾：以管理者身分執行的程式不一定讀得到磁碟映像、下載項目裡的檔（系統的隱私保護）
static Outcome *Install(NSString *domain, NSString *email)
{
    NSFileManager *files = NSFileManager.defaultManager;
    NSString *source = [NSTemporaryDirectory() stringByAppendingPathComponent:[@"MyriagentHubSetup-" stringByAppendingString:NSUUID.UUID.UUIDString]];
    NSError *error = nil;
    if (![files copyItemAtPath:[NSBundle.mainBundle.resourcePath stringByAppendingPathComponent:@"package"] toPath:source error:&error])
    {
        [files removeItemAtPath:source error:nil];
        return [Outcome failed:[@"讀不到安裝程式內含的檔案：" stringByAppendingString:error.localizedDescription ?: @""]];
    }
    NSString *script = [NSString stringWithFormat:@"SOURCE=%@\nSHA256=%@\nDOMAIN=%@\nEMAIL=%@\n%@", Quoted(source), TEXT(PACKAGE_SHA256), Quoted(domain), Quoted(email), kInstall];
    Outcome *outcome = RunElevated(script, @"要安裝 Myriagent Hub（在背景執行的系統服務），請輸入這台 Mac 的管理者密碼。");
    [files removeItemAtPath:source error:nil];
    return outcome;
}

static BOOL HubInstalled(void)
{
    return [NSFileManager.defaultManager fileExistsAtPath:[kInstallRoot stringByAppendingPathComponent:@"current/MyriagentHub"]];
}

static NSString *VersionText(void)
{
    return [NSBundle.mainBundle objectForInfoDictionaryKey:@"CFBundleShortVersionString"] ?: @"";
}

// ---------------------------------------------------------------- 視窗

static const CGFloat kWidth = 560, kHeight = 420, kMargin = 28;

@interface Setup : NSObject <NSApplicationDelegate, NSWindowDelegate>
@property NSWindow *window;
@property NSView *form, *finish;
@property NSTextField *intro, *domain, *email, *status;
@property NSTextView *summary;
@property NSProgressIndicator *bar;
@property NSButton *primary, *secondary, *removeButton;
@property NSTimer *poll;
@property NSDate *started;
@property NSString *url;
/// 可以不填網域：已經裝著、或移除之後資料還在（設定檔只有管理者讀得到，這裡沒辦法先填好）
@property BOOL keepsDomain;
@property BOOL running, finished, installed;
@end

@implementation Setup

- (void)applicationDidFinishLaunching:(NSNotification *)notification
{
    [self build];
    [self.window center];
    [self.window makeKeyAndOrderFront:nil];
    [self.window makeFirstResponder:self.domain];
    [NSApp activateIgnoringOtherApps:YES];
}

- (BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication *)app { return YES; }

- (BOOL)applicationSupportsSecureRestorableState:(NSApplication *)app { return YES; }

// 換版到一半不能關：服務可能停在中間
- (NSApplicationTerminateReply)applicationShouldTerminate:(NSApplication *)app { return self.running ? NSTerminateCancel : NSTerminateNow; }

- (BOOL)windowShouldClose:(NSWindow *)window { return !self.running; }

/// 由上往下排的座標（top 是離內容區上緣多遠）
- (void)place:(NSView *)view in:(NSView *)parent top:(CGFloat)top height:(CGFloat)height
{
    view.frame = NSMakeRect(kMargin, parent.frame.size.height - top - height, kWidth - 2 * kMargin, height);
    [parent addSubview:view];
}

- (NSTextField *)label:(NSString *)text size:(CGFloat)size secondary:(BOOL)secondary
{
    NSTextField *label = [NSTextField wrappingLabelWithString:text];
    label.font = [NSFont systemFontOfSize:size];
    label.selectable = NO;
    if (secondary)
        label.textColor = NSColor.secondaryLabelColor;
    return label;
}

- (NSTextField *)field:(NSString *)placeholder
{
    NSTextField *field = [NSTextField textFieldWithString:@""];
    field.placeholderString = placeholder;
    field.font = [NSFont systemFontOfSize:13];
    field.usesSingleLineMode = YES;
    field.cell.scrollable = YES;
    return field;
}

- (void)build
{
    self.installed = HubInstalled();
    self.keepsDomain = self.installed || [NSFileManager.defaultManager fileExistsAtPath:kDataRoot];
    self.window = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, kWidth, kHeight)
                                              styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable
                                                backing:NSBackingStoreBuffered
                                                  defer:NO];
    self.window.title = @"安裝 Myriagent Hub";
    self.window.releasedWhenClosed = NO;
    self.window.delegate = self;
    NSView *content = self.window.contentView;

    NSImageView *icon = [NSImageView imageViewWithImage:NSApp.applicationIconImage];
    icon.frame = NSMakeRect(kMargin, kHeight - 24 - 48, 48, 48);
    [content addSubview:icon];
    NSTextField *title = [NSTextField labelWithString:Trimmed([@"Myriagent Hub " stringByAppendingString:VersionText()])];
    title.font = [NSFont systemFontOfSize:20 weight:NSFontWeightSemibold];
    title.frame = NSMakeRect(kMargin + 60, kHeight - 24 - 38, kWidth - 2 * kMargin - 60, 28);
    [content addSubview:title];

    self.form = [[NSView alloc] initWithFrame:NSMakeRect(0, 100, kWidth, kHeight - 84 - 100)];
    [content addSubview:self.form];
    self.intro = [self label:self.installed ? @"這台已經安裝 Hub。按「更新」會換成這一版，設定、帳號與對話都會保留。"
                                            : @"Hub 讓你的多台電腦同步，並可以用手機或瀏覽器操作。它會在這台 Mac 的背景一直執行，並自動更新。"
                        size:13
                   secondary:NO];
    [self place:self.intro in:self.form top:0 height:36];
    [self place:[self label:@"網域名稱" size:12 secondary:NO] in:self.form top:46 height:16];
    self.domain = [self field:self.keepsDomain ? @"不填就維持原本的設定" : @"hub.example.com"];
    [self place:self.domain in:self.form top:65 height:24];
    [self place:[self label:@"電子郵件（選填：憑證有問題時 Let's Encrypt 會寄信通知）" size:12 secondary:NO] in:self.form top:98 height:16];
    self.email = [self field:self.keepsDomain ? @"不填就維持原本的設定" : @"you@example.com"];
    [self place:self.email in:self.form top:117 height:24];
    [self place:[self label:@"安裝之前請先確認：\n• 網域名稱的 DNS 已經指到這台 Mac 的對外 IP\n• 路由器把 TCP 443 轉送到這台 Mac\n• 這台 Mac 會一直開著（安裝後不會自動睡眠，筆電要接電源、不要闔上）" size:12 secondary:YES]
              in:self.form
             top:154
          height:80];
    self.domain.nextKeyView = self.email;
    self.email.nextKeyView = self.domain;

    self.finish = [[NSView alloc] initWithFrame:self.form.frame];
    self.finish.hidden = YES;
    [content addSubview:self.finish];
    self.summary = [[NSTextView alloc] initWithFrame:NSMakeRect(kMargin - 5, 0, kWidth - 2 * kMargin + 10, self.finish.frame.size.height)];
    self.summary.editable = NO;
    self.summary.drawsBackground = NO;
    self.summary.textContainerInset = NSZeroSize;
    [self.finish addSubview:self.summary];

    self.bar = [[NSProgressIndicator alloc] initWithFrame:NSMakeRect(kMargin, 82, kWidth - 2 * kMargin, 12)];
    self.bar.indeterminate = NO;
    self.bar.maxValue = 100;
    self.bar.hidden = YES;
    [content addSubview:self.bar];
    self.status = [self label:@"" size:12 secondary:NO];
    self.status.frame = NSMakeRect(kMargin, 58, kWidth - 2 * kMargin, 18);
    [content addSubview:self.status];

    self.primary = [NSButton buttonWithTitle:self.installed ? @"更新" : @"安裝" target:self action:@selector(next:)];
    self.primary.keyEquivalent = @"\r";
    self.primary.frame = NSMakeRect(kWidth - kMargin - 100 + 6, 16, 100, 32);
    [content addSubview:self.primary];
    self.secondary = [NSButton buttonWithTitle:@"取消" target:self.window action:@selector(performClose:)];
    self.secondary.keyEquivalent = @"\033";
    self.secondary.frame = NSMakeRect(kWidth - kMargin - 200 + 6, 16, 96, 32);
    [content addSubview:self.secondary];
    self.removeButton = [NSButton buttonWithTitle:@"移除 Hub…" target:self action:@selector(askRemove:)];
    self.removeButton.frame = NSMakeRect(kMargin - 6, 16, 120, 32);
    self.removeButton.hidden = !self.installed;
    [content addSubview:self.removeButton];
}

- (void)setBusy:(BOOL)busy
{
    self.running = busy;
    for (NSControl *control in @[ self.primary, self.secondary, self.removeButton, self.domain, self.email ])
        control.enabled = !busy;
    [self.window standardWindowButton:NSWindowCloseButton].enabled = !busy;
    self.bar.hidden = !busy;
    self.bar.doubleValue = 0;
}

- (void)say:(NSString *)text failed:(BOOL)failed
{
    self.status.stringValue = text;
    self.status.textColor = failed ? NSColor.systemRedColor : NSColor.labelColor;
}

- (void)next:(id)sender
{
    if (self.running)
        return;
    if (self.finished)
    {
        // 憑證申請要一分鐘左右：瀏覽器開到的可能還是暫時的憑證，說明文字裡有寫
        if ([self.url hasPrefix:@"https://"])
            [NSWorkspace.sharedWorkspace openURL:[NSURL URLWithString:self.url]];
        [NSApp terminate:nil];
        return;
    }
    NSString *domain = Trimmed(self.domain.stringValue), *email = Trimmed(self.email.stringValue);
    if (domain.length == 0 && !self.keepsDomain)
    {
        [self say:@"請填網域名稱。" failed:YES];
        [self.window makeFirstResponder:self.domain];
        return;
    }
    [self setBusy:YES];
    [self say:@"正在等你輸入管理者密碼…" failed:NO];
    self.started = NSDate.date;
    self.poll = [NSTimer scheduledTimerWithTimeInterval:0.3 target:self selector:@selector(readProgress:) userInfo:nil repeats:YES];
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        Outcome *outcome = Install(domain, email);
        dispatch_async(dispatch_get_main_queue(), ^{ [self installDone:outcome]; });
    });
}

/// 以管理者身分執行的程式的輸出要等它結束才拿得到：進度讀更新程式同時寫的檔
- (void)readProgress:(NSTimer *)timer
{
    NSString *path = [kInstallRoot stringByAppendingPathComponent:@"logs/setup-progress.txt"];
    NSDate *written = [NSFileManager.defaultManager attributesOfItemAtPath:path error:nil].fileModificationDate;
    if (written == nil || [written compare:self.started] == NSOrderedAscending)
        return;
    NSString *text = [NSString stringWithContentsOfFile:path encoding:NSUTF8StringEncoding error:nil];
    for (NSString *line in [text componentsSeparatedByString:@"\n"].reverseObjectEnumerator)
    {
        if (![line hasPrefix:@"@step "])
            continue;
        NSArray<NSString *> *parts = [line componentsSeparatedByString:@" "];
        if (parts.count < 3)
            return;
        self.bar.doubleValue = parts[1].doubleValue;
        [self say:[[[parts subarrayWithRange:NSMakeRange(2, parts.count - 2)] componentsJoinedByString:@" "] stringByAppendingString:@"…"] failed:NO];
        return;
    }
}

- (void)installDone:(Outcome *)outcome
{
    [self.poll invalidate];
    self.poll = nil;
    [self setBusy:NO];
    if (!outcome.ok)
    {
        [self failed:outcome title:@"沒有安裝成功" retry:@"重試"];
        return;
    }
    self.finished = YES;
    self.url = outcome.url ?: @"";
    [self showSummary:outcome];
}

- (void)showSummary:(Outcome *)outcome
{
    NSDictionary *plain = @{ NSFontAttributeName : [NSFont systemFontOfSize:13], NSForegroundColorAttributeName : NSColor.labelColor };
    NSDictionary *quiet = @{ NSFontAttributeName : [NSFont systemFontOfSize:12], NSForegroundColorAttributeName : NSColor.secondaryLabelColor };
    NSDictionary *mono = @{ NSFontAttributeName : [NSFont monospacedSystemFontOfSize:13 weight:NSFontWeightSemibold], NSForegroundColorAttributeName : NSColor.labelColor };
    NSMutableAttributedString *text = [NSMutableAttributedString new];
    void (^add)(NSString *, NSDictionary *) = ^(NSString *value, NSDictionary *style) { [text appendAttributedString:[[NSAttributedString alloc] initWithString:value attributes:style]]; };
    add([outcome.message stringByAppendingString:@"\n\n"], plain);
    add(@"網址　", plain);
    add([self.url stringByAppendingString:@"\n"], mono);
    if (outcome.password)
    {
        add(@"帳號　", plain);
        add([outcome.user stringByAppendingString:@"\n"], mono);
        add(@"密碼　", plain);
        add([outcome.password stringByAppendingString:@"\n\n"], mono);
        add(@"請先把密碼記下來（可以選取拷貝），登入後可以在「帳戶」頁改成自己的。\n\n", plain);
    }
    else
        add(@"\n帳號密碼和原本的一樣。\n\n", plain);
    add(@"第一次安裝要一分鐘左右才會拿到正式的憑證，這之前瀏覽器會顯示不安全的警告。之後有新版會在凌晨自動更新。\n"
         "登入之後，到每台電腦的 Myriagent「設定 → 多電腦同步」填上這個網址就能配對。", quiet);
    [self.summary.textStorage setAttributedString:text];
    self.form.hidden = YES;
    self.finish.hidden = NO;
    [self say:@"" failed:NO];
    self.primary.title = @"開啟網頁";
    self.secondary.title = @"關閉";
    self.removeButton.hidden = YES;
}

- (void)failed:(Outcome *)outcome title:(NSString *)title retry:(NSString *)retry
{
    if (outcome.cancelled)
    {
        [self say:@"沒有輸入管理者密碼，什麼都沒有改變。" failed:NO];
        return;
    }
    [self say:[title stringByAppendingString:@"。"] failed:YES];
    if (retry)
        self.primary.title = retry;
    NSAlert *alert = [NSAlert new];
    alert.alertStyle = NSAlertStyleWarning;
    alert.messageText = title;
    NSArray *tail = outcome.details.count > 12 ? [outcome.details subarrayWithRange:NSMakeRange(outcome.details.count - 12, 12)] : outcome.details;
    alert.informativeText = tail.count > 0 ? [NSString stringWithFormat:@"%@\n\n%@", outcome.message, [tail componentsJoinedByString:@"\n"]] : outcome.message;
    [alert addButtonWithTitle:@"好"];
    [alert beginSheetModalForWindow:self.window completionHandler:nil];
}

- (void)askRemove:(id)sender
{
    NSAlert *alert = [NSAlert new];
    alert.messageText = @"要移除這台 Mac 的 Hub 嗎？";
    alert.informativeText = @"移除之後電腦之間不再同步，手機與瀏覽器也連不進來。帳號、對話與設定會留在這台 Mac 上，之後再安裝會沿用。";
    [alert addButtonWithTitle:@"移除"].hasDestructiveAction = YES;
    [alert addButtonWithTitle:@"取消"];
    [alert beginSheetModalForWindow:self.window
                  completionHandler:^(NSModalResponse response) {
                      if (response == NSAlertFirstButtonReturn)
                          [self remove];
                  }];
}

- (void)remove
{
    [self setBusy:YES];
    self.bar.hidden = YES;
    [self say:@"正在移除…" failed:NO];
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        Outcome *outcome = RunElevated(kUninstall, @"要移除 Myriagent Hub，請輸入這台 Mac 的管理者密碼。");
        dispatch_async(dispatch_get_main_queue(), ^{
            [self setBusy:NO];
            if (!outcome.ok)
            {
                [self failed:outcome title:@"沒有移除成功" retry:nil];
                return;
            }
            self.removeButton.hidden = YES;
            self.primary.title = @"安裝";
            self.intro.stringValue = outcome.message;
            [self say:@"" failed:NO];
        });
    });
}

@end

static NSMenu *MainMenu(void)
{
    // 沒有選單列的話 ⌘C、⌘V、⌘Q 都沒有作用
    NSMenu *bar = [NSMenu new];
    NSMenuItem *app = [bar addItemWithTitle:@"" action:nil keyEquivalent:@""];
    app.submenu = [NSMenu new];
    [app.submenu addItemWithTitle:@"結束" action:@selector(terminate:) keyEquivalent:@"q"];
    NSMenuItem *edit = [bar addItemWithTitle:@"編輯" action:nil keyEquivalent:@""];
    edit.submenu = [[NSMenu alloc] initWithTitle:@"編輯"];
    [edit.submenu addItemWithTitle:@"還原" action:@selector(undo:) keyEquivalent:@"z"];
    [edit.submenu addItemWithTitle:@"剪下" action:@selector(cut:) keyEquivalent:@"x"];
    [edit.submenu addItemWithTitle:@"拷貝" action:@selector(copy:) keyEquivalent:@"c"];
    [edit.submenu addItemWithTitle:@"貼上" action:@selector(paste:) keyEquivalent:@"v"];
    [edit.submenu addItemWithTitle:@"全選" action:@selector(selectAll:) keyEquivalent:@"a"];
    return bar;
}

static NSString *Argument(NSString *name)
{
    NSArray<NSString *> *arguments = NSProcessInfo.processInfo.arguments;
    NSUInteger index = [arguments indexOfObject:name];
    return index == NSNotFound || index + 1 >= arguments.count ? @"" : arguments[index + 1];
}

static int Quiet(void)
{
    if (geteuid() != 0)
    {
        fputs("請以 sudo 執行。\n", stderr);
        return 3;
    }
    Outcome *outcome = Install(Trimmed(Argument(@"--domain")), Trimmed(Argument(@"--email")));
    for (NSString *line in outcome.details)
        puts(line.UTF8String);
    puts(outcome.message.UTF8String);
    if (outcome.url)
        printf("網址：%s\n", outcome.url.UTF8String);
    if (outcome.password)
        printf("帳號：%s\n密碼：%s\n", outcome.user.UTF8String, outcome.password.UTF8String);
    return outcome.ok ? 0 : 1;
}

#ifdef SNAPSHOT
/// 只在檢查畫面時編進去（package-hub-setup.sh --snapshot）：把視窗的幾個狀態畫成圖，不顯示在螢幕上
static void Snapshot(Setup *setup, NSString *folder, NSString *name)
{
    NSView *view = setup.window.contentView;
    NSBitmapImageRep *image = [view bitmapImageRepForCachingDisplayInRect:view.bounds];
    [view cacheDisplayInRect:view.bounds toBitmapImageRep:image];
    [[image representationUsingType:NSBitmapImageFileTypePNG properties:@{}] writeToFile:[folder stringByAppendingPathComponent:[name stringByAppendingString:@".png"]] atomically:YES];
}

static void Snapshots(Setup *setup, NSString *folder)
{
    for (NSAppearanceName look in @[ NSAppearanceNameAqua, NSAppearanceNameDarkAqua ])
    {
        NSString *suffix = look == NSAppearanceNameAqua ? @"light" : @"dark";
        NSApp.appearance = [NSAppearance appearanceNamed:look];
        [setup build];
        setup.window.backgroundColor = NSColor.windowBackgroundColor;
        Snapshot(setup, folder, [@"form-" stringByAppendingString:suffix]);
        [setup setBusy:YES];
        setup.bar.doubleValue = 60;
        [setup say:@"正在啟動服務…" failed:NO];
        Snapshot(setup, folder, [@"busy-" stringByAppendingString:suffix]);
        [setup setBusy:NO];
        Outcome *outcome = [Outcome fromOutput:@"@url https://hub.example.com/\n@login admin ab2c-de3f-gh4j-km5n\n@done ok Hub 0.2.100 已安裝並啟動。\nexit=0"];
        setup.url = outcome.url;
        [setup showSummary:outcome];
        Snapshot(setup, folder, [@"done-" stringByAppendingString:suffix]);
    }
}
#endif

int main(int argc, const char *argv[])
{
    @autoreleasepool
    {
        if ([NSProcessInfo.processInfo.arguments containsObject:@"--quiet"])
            return Quiet();
        NSApplication *app = NSApplication.sharedApplication;
        app.activationPolicy = NSApplicationActivationPolicyRegular;
        Setup *setup = [Setup new];
#ifdef SNAPSHOT
        app.activationPolicy = NSApplicationActivationPolicyProhibited;
        Snapshots(setup, Argument(@"--snapshot"));
        return 0;
#endif
        app.mainMenu = MainMenu();
        app.delegate = setup;
        [app run];
    }
    return 0;
}
