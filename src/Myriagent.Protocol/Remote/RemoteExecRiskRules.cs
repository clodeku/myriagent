using System.Text.RegularExpressions;

namespace Myriagent.Remote;

/// <summary>高風險的遠端執行指令：<paramref name="Category"/> 是給人看的種類，<paramref name="Match"/> 是指令裡符合的那一段（截短）</summary>
internal sealed record RemoteExecRisk(string Category, string Match);

/// <summary>
/// 遠端執行指令的高風險判斷（2026-10-25 擁有者要求「高風險例如 UAC 的操作都要到該電腦同意」；docs/sync-protocol.md 14.11）：
/// 符合的指令先在被操作的電腦跳出確認，那台的人按同意才執行（<see cref="RemoteExecRules.ConfirmTimeout"/> 內沒有回應當成拒絕）。
/// <para>
/// 這是給代理誤操作的安全網、不是安全邊界：腳本檔、別名、組字串都繞得過。真正的邊界是指令一律以一般權限執行（app 以系統管理員執行時整個不收），
/// 需要系統管理員的操作由 Windows 的 UAC 在那台電腦的桌面上同意。所以寧可多問：關機與結束系統程序、格式化與磁碟分割、開機與復原設定、
/// 要求或繞過系統管理員權限、系統範圍的登錄檔、刪除系統資料夾／使用者資料夾的根／整顆磁碟、帳戶與檔案權限、防毒防火牆與安全設定、
/// 服務與驅動程式、移除已安裝的程式、看不到內容的指令（編碼過的、下載後直接執行的）。
/// </para>
/// 比對前轉小寫、拿掉 cmd 的 <c>^</c> 與 PowerShell 的反引號（跳脫字元），再另外以拿掉引號的版本比一次（<c>sh"u"tdown</c>）。
/// 不會被執行的搜尋樣式（<c>-match "python|bash"</c>、grep 的樣式）先遮掉；刪除時在系統資料夾裡被執行的程式不算要刪的位置。純函式
/// </summary>
internal static class RemoteExecRiskRules
{
    public const string Power = "關機、重新開機、睡眠或結束系統程序";

    public const string Disk = "格式化或變更磁碟分割";

    public const string Boot = "變更開機、復原或備份設定";

    public const string Elevation = "要求或繞過系統管理員權限";

    public const string Registry = "變更系統範圍的登錄檔";

    public const string Delete = "刪除系統資料夾、使用者資料夾或整顆磁碟";

    public const string Accounts = "變更使用者帳戶或檔案權限";

    public const string Security = "變更防毒、防火牆或安全設定";

    public const string Services = "變更服務或驅動程式";

    public const string Uninstall = "移除已安裝的程式";

    public const string Hidden = "執行看不到內容的指令（編碼過或下載後直接執行）";

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>單字邊界：前後不是英數字、底線或連字號（PowerShell 的動詞-名詞、參數名）</summary>
    private const string B = @"(?<![\w-])";

    private const string E = @"(?![\w-])";

    /// <summary>一段路徑的結尾：字串尾、空白、引號、分隔符號</summary>
    private const string End = @"(?=$|[\s'"";|&),])";

    private static readonly (string Category, Regex Pattern)[] Single =
    [
        (Power, R($@"{B}(shutdown|psshutdown|tsshutdn|logoff)(\.exe)?{E}")),
        (Power, R($@"{B}(restart|stop)-computer{E}")),
        (Power, R(@"setsuspendstate|exitwindowsex|initiatesystemshutdown")),
        (Power, R($@"{B}pmset\s+(sleepnow|(-[abcu]\s+)?(schedule|repeat)){E}")),
        (Power, R(@"tell\s+app(lication)?\s+[^\n]{0,80}?\b(shut\s*down|restart|log\s*out|sleep)\b")),
        (Power, R($@"{B}(stop-process|spps|kill|taskkill(\.exe)?)\b[^\n;|&]*{B}(csrss|wininit|winlogon|lsass|smss|services|svchost|dwm)(\.exe)?{E}")),

        (Disk, R($@"{B}format(\.com)?\s+['""]?[a-z]:")),
        (Disk, R($@"{B}(diskpart|mkfs[\w.]*)(\.exe)?{E}")),
        (Disk, R($@"{B}(format-volume|clear-disk|initialize-disk|set-disk|remove-partition|new-partition|resize-partition|set-partition){E}")),
        (Disk, R($@"{B}cipher(\.exe)?\b[^\n;|&]*\s/w")),
        (Disk, R($@"{B}chkdsk(\.exe)?\b[^\n;|&]*\s/[frx]{E}")),
        (Disk, R($@"{B}convert(\.exe)?\s+[a-z]:\s*/fs")),
        (Disk, R($@"{B}dd\s+[^\n;|&]*\bof=")),

        (Disk, R($@"{B}(diskutil\s+(erase\w*|partitiondisk|reformat|secureerase|zerodisk|randomdisk|resizevolume|apfs\s+(delete|erase|resize)\w*)|newfs_\w+|asr\s+restore){E}")),

        (Boot, R($@"{B}(nvram|bless|tmutil\s+(delete\w*|disable\w*|removedestination)|startosinstall){E}")),
        (Boot, R($@"{B}(bcdedit|bcdboot|bootrec|bootsect|reagentc)(\.exe)?{E}")),
        (Boot, R($@"{B}(vssadmin|wbadmin)(\.exe)?\b[^\n;|&]*\b(delete|resize)\b")),
        (Boot, R($@"{B}wmic(\.exe)?\b[^\n;|&]*shadowcopy[^\n;|&]*\bdelete\b")),
        (Boot, R($@"{B}(disable-computerrestore|enable-computerrestore|restore-computer){E}")),

        (Elevation, R($@"{B}(runas|sudo|gsudo|psexec|psexec64|paexec)(\.exe)?{E}")),
        (Elevation, R(@"with\s+administrator\s+privileges")),
        (Elevation, R(@"-verb\s*:?\s*['""]?runas")),
        (Elevation, R($@"{B}nircmd\w*(\.exe)?\s+elevate")),
        (Elevation, R($@"{B}schtasks(\.exe)?\b[^\n;|&]*/(rl\s+highest|ru\s+['""]?(system|nt authority))")),
        (Elevation, R(@"-runlevel\s+['""]?highest")),
        // 不跳 UAC 就提權的常見手法：自動提權的系統程式＋目前使用者登錄檔裡的開啟指令
        (Elevation, R($@"{B}(fodhelper|computerdefaults|sdclt|eventvwr|cmstp|wsreset|slui)(\.exe)?{E}")),
        (Elevation, R(@"(hkcu|hkey_current_user)[:\\/][^\n;|&]*\\(ms-settings|mscfile|exefile|folder|launcher\.systemsettings)\\shell")),

        (Registry, R($@"{B}reg(\.exe)?\s+(import|restore|load|unload){E}")),
        (Registry, R($@"{B}reg(\.exe)?\s+(add|delete|copy)\s+['""]?(hklm|hkey_local_machine|hkcr|hkey_classes_root|hku|hkey_users)\b")),
        (Registry, R($@"{B}(regedit|regini)(\.exe)?{E}[^\n;|&]*\s/s{E}|{B}regini(\.exe)?{E}")),

        (Accounts, R($@"{B}net1?(\.exe)?\s+(user|localgroup|accounts)\s+\S")),
        (Accounts, R($@"{B}((new|remove|set|enable|disable|rename)-localuser|(add|remove)-localgroupmember|(new|remove|rename|set)-localgroup){E}")),
        (Accounts, R($@"{B}(dscl|sysadminctl|dseditgroup|passwd|chpass){E}")),
        (Accounts, R($@"{B}(chown|chmod|chflags)\b[^\n;|&]*\s-\w*r\w*\b[^\n;|&]*\s(/|~/?|\$home/?|/(users|system|library|applications|usr|etc|bin|sbin|private)(/[^\s/]*)?)(?=$|[\s;|&])")),
        (Accounts, R($@"{B}(takeown|cacls)(\.exe)?{E}")),
        (Accounts, R($@"{B}icacls(\.exe)?\b[^\n;|&]*\s/(grant|deny|remove|setowner|reset|inheritance|restore|setintegritylevel){E}")),
        (Accounts, R($@"{B}set-acl{E}")),

        (Security, R($@"{B}(csrutil|spctl|fdesetup|pfctl|socketfilterfw|tccutil\s+reset|security\s+(delete|unlock|set|add|import|dump)\S*|systemsetup){E}")),
        (Security, R($@"{B}(set|add|remove)-mppreference{E}")),
        (Security, R($@"{B}netsh(\.exe)?\b[^\n;|&]*\b(advfirewall|firewall)\b[^\n;|&]*\b(set|add|delete|reset|import)\b")),
        (Security, R($@"{B}(set|new|remove|disable|enable)-netfirewall(profile|rule){E}")),
        (Security, R($@"{B}(manage-bde|secedit)(\.exe)?{E}")),
        (Security, R($@"{B}(enable|disable|suspend|resume)-bitlocker{E}")),
        (Security, R($@"{B}auditpol(\.exe)?\b[^\n;|&]*/(set|clear|remove){E}")),
        (Security, R($@"{B}wevtutil(\.exe)?\s+(cl|clear-log|sl|set-log){E}")),
        (Security, R($@"{B}(clear-eventlog|set-processmitigation){E}")),

        (Services, R($@"{B}sc(\.exe)?\s+(create|delete|config|failure|sdset){E}")),
        (Services, R($@"{B}(kextload|kextunload|kextutil|kmutil\s+(load|unload|install)|systemextensionsctl){E}")),
        (Services, R($@"{B}launchctl\b[^\n;|&]*(\bsystem/|/library/launchdaemons)")),
        (Services, R($@"{B}(new|remove|set)-service{E}")),
        (Services, R($@"{B}pnputil(\.exe)?\b[^\n;|&]*/(delete-driver|add-driver|remove-device|disable-device){E}")),
        (Services, R($@"{B}dism(\.exe)?\b[^\n;|&]*/(disable-feature|remove-package|remove-capability|remove-driver|set-edition){E}")),
        (Services, R($@"{B}(disable-windowsoptionalfeature|uninstall-windowsfeature|remove-windowscapability){E}")),

        // Mac：刪系統資料夾（含底下）、使用者資料夾與磁碟的根。只看同一個指令裡 rm 後面的位置：前後另外執行 /usr/bin 的程式很常見
        (Delete, R($@"{B}(rm|rmdir|srm|shred|unlink)\b[^\n;|&]*\s['""]?/(system|library|usr|bin|sbin|etc|private/etc|private/var/db|var/db|opt/homebrew)(?=$|[/\s'"";|&),*])")),
        (Delete, R($@"{B}(rm|rmdir|srm|shred|unlink)\b[^\n;|&]*\s['""]?/(applications|users|volumes)(/[^\s/'"";|&),*]*)?/?\*?{End}")),
        (Delete, R($@"{B}find\s+['""]?(/|~/?|\$home/?|/(users|system|library|applications)(/[^\s/]*)?)['""]?\s[^\n;|&]*(-delete|-exec\s+(rm|srm)){E}")),

        (Uninstall, R($@"{B}winget(\.exe)?\s+(uninstall|remove|rm){E}")),
        (Uninstall, R($@"{B}brew\s+(uninstall|remove|rm|autoremove){E}")),
        (Uninstall, R($@"{B}msiexec(\.exe)?\b[^\n;|&]*\s[/-]x")),
        (Uninstall, R($@"{B}(uninstall-package|remove-appxpackage|remove-appxprovisionedpackage|uninstall-module){E}")),
        (Uninstall, R($@"{B}(choco|scoop)(\.exe)?\s+uninstall{E}")),

        // 另開 PowerShell 的 -EncodedCommand（參數名可以只打前面幾個字）
        (Hidden, R($@"{B}(powershell|pwsh)(\.exe)?\b[^\n;|&]*\s-e(c|n(c(o(d(e(d(c(o(m(m(a(n(d)?)?)?)?)?)?)?)?)?)?)?)?)?\s+['""]?[a-z0-9+/=]{{16,}}")),
        (Hidden, R($@"\|\s*(iex|invoke-expression|sh|bash|zsh|powershell|pwsh)(\.exe)?{E}")),
    ];

    /// <summary>直接執行字串的指令（iex）＋解碼或下載：看不到真正執行的內容</summary>
    private static readonly Regex InvokeExpression = R($@"{B}(iex|invoke-expression){E}|\[scriptblock\]::create");

    private static readonly Regex Fetched = R($@"frombase64string|downloadstring|downloaddata|downloadfile|net\.webclient|{B}(invoke-webrequest|iwr|invoke-restmethod|irm|curl|wget|start-bitstransfer){E}");

    /// <summary>刪除（含清空、鏡像覆寫）的指令</summary>
    private static readonly Regex DeleteVerb = R(
        $@"{B}(remove-item|ri|rm|del|erase|rd|rmdir|rimraf|rmtree|shred|clear-content|clear-recyclebin|format-volume)(\.exe)?{E}" +
        @"|\[(system\.)?io\.(file|directory)\]::delete|\.delete\(|" +
        $@"{B}robocopy(\.exe)?\b[^\n;|&]*\s/(mir|purge){E}");

    /// <summary>刪除時要確認的位置：系統資料夾（含底下）、使用者資料夾與整顆磁碟的根</summary>
    private static readonly Regex ProtectedPath = R(
        // 整顆磁碟的根：C:、C:\、C:\*（前面不是英數字，排除 http: 這類）
        $@"(?<![\w\\/.:])[a-z]:[\\/]?\*?{End}" +
        // 系統資料夾與底下
        $@"|(?<!\w)[a-z]:[\\/]+(windows|program files( \(x86\))?|programdata|system volume information|\$recycle\.bin|recovery|boot|efi)(?=$|[\\/\s'"";|&),*])" +
        // 使用者資料夾的根（C:\Users、C:\Users\*）
        $@"|(?<!\w)[a-z]:[\\/]+users[\\/]*\*?{End}" +
        // 系統資料夾的環境變數（含底下）
        @"|(\$env:|%)(windir|systemroot|programfiles|programfiles\(x86\)|programw6432|programdata|commonprogramfiles)\b" +
        // 磁碟與家目錄的根
        $@"|(\$env:(systemdrive|userprofile|homedrive)|%(systemdrive|userprofile|homedrive)%|\$home|(?<![\w~])~)[\\/]*\*?{End}" +
        // Git Bash 的根與磁碟（/、/*、/c/、/c/windows）。兩邊都是數值的 / 是除號（<c>$free / 1GB</c>，列剩餘空間時常見），不是根
        $@"|(?<![\w.~$/-])(?!(?<=(?:\$[\w:.]+|\d\w*|\.\w+|[)\]])\s+)/\s+[$\d(])/\*?{End}|(?<!\w)/[a-z]/\*?{End}|(?<!\w)/[a-z]/(windows|program files|programdata|users/?{End})");

    /// <summary>
    /// 比對用的字串常值（搜尋樣式）：PowerShell 比較運算子（-match、-like、-replace、-eq…）右邊的、Select-String 的 -Pattern、
    /// select-string／findstr／grep／rg 選項之後的第一個參數。它們是資料、不會被執行，裡面的 | 是正規表示式的「或」
    /// （例：<c>Where-Object { $_.Name -match "python|bash" }</c> 以前被當成把輸出交給 bash 執行）
    /// </summary>
    private static readonly Regex PatternOperand = R(
        $@"(?<lead>{B}-[ic]?(eq|ne|gt|ge|lt|le|like|notlike|match|notmatch|contains|notcontains|in|notin|replace|split)\s+" +
        $@"|{B}-pattern(\s*:\s*|\s+)" +
        $@"|{B}(select-string|sls|findstr|grep|egrep|fgrep|rg)(\.exe)?(\s+[-/][a-z][\w-]*)*\s+)" +
        @"(?<q>['""])(?<body>[^'""\n]*)\k<q>");

    /// <summary>
    /// 只拿來顯示的字串：PowerShell 格式運算子 -f 左邊、帶 {0} 這種位置的樣板，與 Write-Host 的引數。是給人看的文字、不是路徑
    /// （2026-12-10 實機：清理完列出剩餘空間的 <c>"C: free {0:N1} GB" -f …</c>，「C:」被當成要刪整顆磁碟，那台沒人同意而被拒）。
    /// 樣板一定要有 {數字}：<c>rm "/c/" -f</c> 的 -f 是參數，引號裡的是要刪的位置
    /// </summary>
    private static readonly Regex FormatTemplate = R(@"(?<q>['""])(?<body>[^'""\n]*\{\d+(,\s*-?\d+)?(:[^}'""\n]*)?\}[^'""\n]*)\k<q>(?=\s*-f(?![\w-]))");

    private static readonly Regex WriteHostText = R($@"(?<lead>{B}write-host\s+)(?<q>['""])(?<body>[^'""\n]*)\k<q>");

    /// <summary>
    /// 被執行的程式與腳本：系統資料夾裡的這種路徑是要執行的程式，不是要刪的資料夾。
    /// 引號裡的可以接著參數（<c>cmd /c "%SystemRoot%\System32\where.exe node"</c>）；路徑裡有萬用字元的不算
    /// </summary>
    private static readonly Regex ProgramPath = R(@"^[^*?]*?\.(exe|com|bat|cmd|ps1|msc|cpl)(?=\s|$)");

    /// <summary>高風險時回原因；不是高風險回 null。<paramref name="shell"/> 目前不影響判斷（各殼層的寫法一起比）</summary>
    public static RemoteExecRisk? Classify(string? shell, string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        // 長的 Base64 資料（傳檔案時寫進指令的內容）先遮起來：它的 + 與 / 會被當成字的邊界，
        // 字串裡剛好出現的 /iex+、+shutdown/ 之類的片段會被當成指令（2026-11-15 使用者回報傳圖片被誤擋）。
        // 遮成一段夠長的英數字，-EncodedCommand 後面接的照樣認得出來
        command = Base64Blob.Replace(command, m => LooksLikeData(m.Value) ? MaskedBlob : m.Value);
        var plain = command.ToLowerInvariant().Replace("^", string.Empty, StringComparison.Ordinal).Replace("`", string.Empty, StringComparison.Ordinal);
        plain = PatternOperand.Replace(plain, MaskPatternOperand);
        plain = WriteHostText.Replace(FormatTemplate.Replace(plain, MaskPatternOperand), MaskPatternOperand);
        var unquoted = plain.Replace("\"", string.Empty, StringComparison.Ordinal).Replace("'", string.Empty, StringComparison.Ordinal);
        return Check(plain) ?? (unquoted == plain ? null : Check(unquoted));
    }

    /// <summary>搜尋樣式（與只拿來顯示的字串）的內容換成一個字；雙引號裡有 <c>$( )</c> 的不換（PowerShell 會執行它：<c>"$(iwr … | iex)"</c>）</summary>
    private static string MaskPatternOperand(Match match)
    {
        var quote = match.Groups["q"].Value;
        if (quote == "\"" && match.Groups["body"].Value.Contains("$(", StringComparison.Ordinal))
            return match.Value;
        return match.Groups["lead"].Value + quote + "x" + quote;
    }

    private static RemoteExecRisk? Check(string text)
    {
        foreach (var (category, pattern) in Single)
        {
            var match = pattern.Match(text);
            if (match.Success)
                return new RemoteExecRisk(category, Clip(match.Value));
        }

        var invoke = InvokeExpression.Match(text);
        if (invoke.Success && Fetched.IsMatch(text))
            return new RemoteExecRisk(Hidden, Clip(invoke.Value));

        var delete = DeleteVerb.Match(text);
        if (delete.Success && FirstProtectedTarget(text) is { } path)
            return new RemoteExecRisk(Delete, Clip(delete.Value.Trim() + " … " + path.Trim()));
        return null;
    }

    /// <summary>
    /// 指令裡第一個刪除時要確認的位置。在系統資料夾裡被執行的程式（<c>&amp; C:\Windows\System32\tar.exe</c>、<c>"C:\Program Files\Git\bin\git.exe"</c>）不算：
    /// 那是要執行的程式、不是要刪的資料夾（例：解壓縮之後刪掉自己的 tar 檔，以前 tar.exe 的路徑被判成刪除系統資料夾）。
    /// 帶萬用字元的照樣算（<c>C:\Windows\Temp\*.exe</c>）
    /// </summary>
    private static string? FirstProtectedTarget(string text)
    {
        for (var match = ProtectedPath.Match(text); match.Success; match = match.NextMatch())
        {
            if (!IsProgramPath(text, match))
                return match.Value;
        }

        return null;
    }

    /// <summary>從符合的位置接到整段路徑（在引號裡就到對應的引號，否則到空白或分隔符號），看它是不是程式</summary>
    private static bool IsProgramPath(string text, Match match)
    {
        var quote = (match.Index > 0 && text[match.Index - 1] is '"' or '\'') ? text[match.Index - 1] : '\0';
        var end = match.Index + match.Length;
        while (end < text.Length && (quote != '\0' ? text[end] != quote : !IsPathEnd(text[end])))
            end++;
        return ProgramPath.IsMatch(text[match.Index..end]);
    }

    private static bool IsPathEnd(char ch) => char.IsWhiteSpace(ch) || ch is '\'' or '"' or ';' or '|' or '&' or '(' or ')' or ',';

    /// <summary>可能是 Base64 資料的一段（只有 Base64 的字元、至少 64 個）</summary>
    private static readonly Regex Base64Blob = new(@"[A-Za-z0-9+/]{64,}={0,2}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>遮掉之後的樣子（英數字，不含任何會被比對的字）</summary>
    private const string MaskedBlob = "b64data0b64data0b64data0";

    /// <summary>
    /// 看起來是資料而不是路徑或指令：大小寫字母與數字都有不少，斜線不密集（路徑每幾個字就一個斜線；Base64 平均 64 個字才一個 / 一個 +）
    /// </summary>
    private static bool LooksLikeData(string run)
    {
        int upper = 0, lower = 0, digit = 0, sep = 0;
        foreach (var ch in run)
        {
            if (ch is >= 'A' and <= 'Z')
                upper++;
            else if (ch is >= 'a' and <= 'z')
                lower++;
            else if (ch is >= '0' and <= '9')
                digit++;
            else if (ch is '/' or '+')
                sep++;
        }

        return upper >= run.Length / 8 && lower >= run.Length / 8 && digit >= run.Length / 32 && sep * 12 <= run.Length;
    }

    private static Regex R(string pattern) => new(pattern, Options, TimeSpan.FromSeconds(1));

    private static string Clip(string value)
    {
        var text = value.Trim();
        return text.Length <= 80 ? text : text[..80] + "…";
    }
}
