using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MyriagentHubSetup;

/// <summary>
/// Hub 的安裝程式：解出內含的套件、執行裡面的 <c>MyriagentHubUpdater install</c>，把它回報的進度畫出來；已經裝過就換成這一版（設定與資料都留著）。
/// 安靜安裝：<c>/quiet /domain:hub.example.com [/email:you@example.com]</c>（結束碼 0 成功；過程與第一次登入的密碼寫在標準輸出，要導向檔案才看得到）
/// </summary>
internal static class Program
{
    internal const string AppName = "Myriagent Hub";

    [STAThread]
    private static int Main(string[] args)
    {
        var domain = Value(args, "domain");
        var email = Value(args, "email");
        if (args.Any(a => Is(a, "quiet")))
        {
            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            var result = Installer.Run(domain ?? string.Empty, email ?? string.Empty, output.WriteLine);
            if (!result.Ok)
                output.WriteLine(result.Message);
            return result.Ok ? 0 : 1;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var form = new SetupForm(domain, email);
        Application.Run(form);
        return form.ExitCode;
    }

    /// <summary>「/名稱」或「-名稱」（從 Git Bash 執行時 / 開頭的會被改成路徑）</summary>
    private static bool Is(string arg, string name) => string.Equals(arg, "/" + name, StringComparison.OrdinalIgnoreCase) || string.Equals(arg, "-" + name, StringComparison.OrdinalIgnoreCase);

    private static string? Value(string[] args, string name)
        => args.Where(a => a.Length > name.Length + 2 && (a[0] == '/' || a[0] == '-') && a.IndexOf(name + ":", 1, StringComparison.OrdinalIgnoreCase) == 1).Select(a => a.Substring(name.Length + 2)).FirstOrDefault();

    internal static string VersionText
    {
        get
        {
            var v = typeof(Program).Assembly.GetName().Version;
            return v == null ? string.Empty : v.Major + "." + v.Minor + "." + v.Build;
        }
    }
}

internal sealed class InstallResult
{
    public InstallResult(bool ok, string message, string? login = null, string? url = null)
    {
        Ok = ok;
        Message = message;
        Login = login;
        Url = url;
    }

    public bool Ok { get; }

    public string Message { get; }

    /// <summary>第一次登入的「帳號 密碼」；已經換過密碼時是 null</summary>
    public string? Login { get; }

    public string? Url { get; }
}

/// <summary>這台原本裝的（更新時預先填好網域）</summary>
internal sealed class ExistingHub
{
    /// <summary>和 MyriagentHubUpdater 的預設位置相同</summary>
    private const string InstallRoot = @"C:\Services\MyriagentHub";

    private const string ConfigFile = @"C:\ProgramData\MyriagentHub\config\appsettings.Production.json";

    public bool Installed { get; private set; }

    public string Domain { get; private set; } = string.Empty;

    public string Email { get; private set; } = string.Empty;

    public static ExistingHub Read()
    {
        var found = new ExistingHub { Installed = File.Exists(Path.Combine(InstallRoot, "current", "MyriagentHub.exe")) };
        try
        {
            if (File.Exists(ConfigFile) && new JavaScriptSerializer().DeserializeObject(File.ReadAllText(ConfigFile, Encoding.UTF8)) is Dictionary<string, object> root
                && root.TryGetValue("Hub", out var hubValue) && hubValue is Dictionary<string, object> hub)
            {
                found.Domain = hub.TryGetValue("ServerDomain", out var domain) ? domain as string ?? string.Empty : string.Empty;
                if (hub.TryGetValue("Acme", out var acmeValue) && acmeValue is Dictionary<string, object> acme && acme.TryGetValue("Email", out var email))
                    found.Email = email as string ?? string.Empty;
            }
        }
        catch (Exception)
        {
            // 讀不懂：當成沒有，更新程式會說清楚
        }
        return found;
    }
}

internal static class Installer
{
    /// <summary>換版要複製資料庫、逐檔掃描的防毒軟體會慢：最多等這麼久</summary>
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(45);

    /// <summary>解開、執行、清理。<paramref name="onLine"/> 是更新程式的每一行輸出（@step、@done、其他是細節），在背景執行緒上叫；不丟例外</summary>
    public static InstallResult Run(string domain, string email, Action<string> onLine)
    {
        string? work = null;
        try
        {
            if (!Environment.Is64BitOperatingSystem || Environment.OSVersion.Version.Major < 10)
                return new InstallResult(false, "需要 64 位元的 Windows 10、Windows 11 或 Windows Server 2019 以上。");
            var assembly = typeof(Installer).Assembly;
            var names = assembly.GetManifestResourceNames().Where(n => n.StartsWith("package/", StringComparison.Ordinal)).ToArray();
            if (names.Length != 3)
                return new InstallResult(false, "這個安裝程式沒有內含程式檔案，請重新下載。");

            onLine("@step 1 正在解開檔案");
            work = CreatePrivateFolder();
            var package = Directory.CreateDirectory(Path.Combine(work, "package")).FullName;
            foreach (var name in names)
            {
                using var from = assembly.GetManifestResourceStream(name)!;
                using var to = new FileStream(Path.Combine(package, Path.GetFileName(name.Replace('/', Path.DirectorySeparatorChar))), FileMode.CreateNew);
                from.CopyTo(to);
            }
            var run = Path.Combine(work, "run");
            // 套件的簽章由更新程式驗；這裡解開的來源是安裝程式自己，資料夾只有系統管理員寫得進去
            ZipFile.ExtractToDirectory(Directory.GetFiles(package, "*.zip").Single(), run);
            var updater = Path.Combine(run, "MyriagentHubUpdater.exe");
            if (!File.Exists(updater))
                return new InstallResult(false, "安裝程式內含的檔案不完整，請重新下載。");

            var done = string.Empty;
            string? login = null, url = null;
            var start = new ProcessStartInfo(updater, "install --from " + Quote(package) + " --domain " + Quote(domain) + " --email " + Quote(email))
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var process = Process.Start(start);
            if (process == null)
                return new InstallResult(false, "無法啟動安裝。");
            using var timer = new System.Threading.Timer(_ =>
            {
                try { process.Kill(); } catch (Exception) { /* 已經結束 */ }
            }, null, InstallTimeout, Timeout.InfiniteTimeSpan);
            string? line;
            while ((line = process.StandardOutput.ReadLine()) != null)
            {
                if (line.StartsWith("@login ", StringComparison.Ordinal))
                    login = line.Substring("@login ".Length);
                else if (line.StartsWith("@url ", StringComparison.Ordinal))
                    url = line.Substring("@url ".Length);
                else if (line.StartsWith("@done ", StringComparison.Ordinal))
                    done = Regex.Replace(line, "^@done (ok|fail) ", string.Empty);
                onLine(line);
            }
            process.WaitForExit();
            return process.ExitCode == 0
                ? new InstallResult(true, done, login, url)
                : new InstallResult(false, done.Length > 0 ? done : "安裝沒有完成（結束碼 " + process.ExitCode + "）。");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, "安裝沒有完成：" + ex.Message);
        }
        finally
        {
            if (work != null)
                TryDelete(work);
        }
    }

    /// <summary>只有系統管理員與系統寫得進去的新資料夾：使用者的暫存資料夾誰都改得到，要以系統管理員執行的檔不能放那裡</summary>
    private static string CreatePrivateFolder()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "MyriagentHubSetup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path, security);
        return path;
    }

    /// <summary>網域、信箱與路徑裡都不該有引號與反斜線結尾：拿掉引號、包起來</summary>
    private static string Quote(string value) => "\"" + value.Replace("\"", string.Empty).TrimEnd('\\') + "\"";

    private static void TryDelete(string directory)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
                return;
            }
            catch (Exception)
            {
                Thread.Sleep(500);
            }
        }
    }
}

internal sealed class SetupForm : Form
{
    private readonly ExistingHub existing = ExistingHub.Read();
    private readonly TextBox domain;
    private readonly TextBox email;
    private readonly Label status;
    private readonly ProgressBar bar;
    private readonly Button install;
    private readonly Button cancel;
    private readonly Panel form;
    private readonly Panel finish;
    private readonly TextBox summary;
    private readonly StringBuilder details = new();
    private string url = string.Empty;
    private bool running;

    public SetupForm(string? domainText, string? emailText)
    {
        ExitCode = 1;
        Text = "安裝 " + Program.AppName;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 392);
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch (Exception)
        {
            // 沒有圖示照樣安裝
        }

        var title = new Label { Text = (Program.AppName + " " + Program.VersionText).Trim(), Font = new Font(Font.FontFamily, Font.Size + 4F, FontStyle.Bold), Location = new Point(24, 18), Size = new Size(512, 32) };
        form = new Panel { Location = new Point(0, 54), Size = new Size(560, 226) };
        form.Controls.Add(new Label
        {
            Text = existing.Installed
                ? "這台已經安裝 Hub。按「更新」會換成這一版，設定、帳號與對話都會保留。"
                : "Hub 讓你的多台電腦同步，並可以用手機或瀏覽器操作。它會以 Windows 服務在這台電腦上一直執行，並自動更新。",
            Location = new Point(24, 0),
            Size = new Size(512, 40),
        });
        form.Controls.Add(new Label { Text = "網域名稱（例如 hub.example.com）", Location = new Point(24, 48), Size = new Size(512, 20) });
        domain = new TextBox { Location = new Point(24, 70), Size = new Size(512, 26), Text = domainText ?? existing.Domain };
        form.Controls.Add(domain);
        form.Controls.Add(new Label { Text = "電子郵件（選填：憑證有問題時 Let's Encrypt 會寄信通知）", Location = new Point(24, 104), Size = new Size(512, 20) });
        email = new TextBox { Location = new Point(24, 126), Size = new Size(512, 26), Text = emailText ?? existing.Email };
        form.Controls.Add(email);
        form.Controls.Add(new Label
        {
            Text = "安裝之前請先確認：\r\n• 網域名稱的 DNS 已經指到這台電腦的對外 IP\r\n• 路由器把 TCP 443 轉送到這台電腦",
            ForeColor = SystemColors.GrayText,
            Location = new Point(24, 162),
            Size = new Size(512, 62),
        });
        finish = new Panel { Location = form.Location, Size = form.Size, Visible = false };
        summary = new TextBox
        {
            Location = new Point(24, 0),
            Size = new Size(512, 222),
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = SystemColors.Control,
            ScrollBars = ScrollBars.Vertical,
            TabStop = false,
        };
        finish.Controls.Add(summary);
        bar = new ProgressBar { Location = new Point(24, 288), Size = new Size(512, 16), Visible = false };
        status = new Label { Location = new Point(24, 310), Size = new Size(512, 22) };
        install = new Button { Text = existing.Installed ? "更新" : "安裝", Location = new Point(344, 346), Size = new Size(92, 30) };
        cancel = new Button { Text = "取消", Location = new Point(444, 346), Size = new Size(92, 30) };
        install.Click += (_, _) => Next();
        cancel.Click += (_, _) => Close();
        AcceptButton = install;
        CancelButton = cancel;
        Controls.AddRange(new Control[] { title, form, finish, bar, status, install, cancel });
    }

    public int ExitCode { get; private set; }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 換版到一半不能關：服務可能停在中間
        if (running)
            e.Cancel = true;
        base.OnFormClosing(e);
    }

    private void Next()
    {
        if (running)
            return;
        if (ExitCode == 0)
        {
            // 憑證申請要一分鐘左右：瀏覽器開到的可能還是舊的自簽憑證，說明文字裡有寫
            try { if (url.StartsWith("https://", StringComparison.Ordinal)) Process.Start(new ProcessStartInfo("explorer.exe", url) { UseShellExecute = false }); } catch (Exception) { /* 沒有瀏覽器：網址就在畫面上 */ }
            Close();
            return;
        }
        if (domain.Text.Trim().Length == 0)
        {
            status.ForeColor = Color.Firebrick;
            status.Text = "請填網域名稱。";
            domain.Focus();
            return;
        }

        running = true;
        install.Enabled = cancel.Enabled = domain.Enabled = email.Enabled = false;
        bar.Value = 0;
        bar.Visible = true;
        status.ForeColor = SystemColors.ControlText;
        status.Text = "正在準備…";
        details.Clear();
        string domainText = domain.Text.Trim(), emailText = email.Text.Trim();
        new Thread(() =>
        {
            var result = Installer.Run(domainText, emailText, line => Post(() => Progress(line)));
            Post(() => Done(result));
        }) { IsBackground = true, Name = "setup" }.Start();
    }

    private void Progress(string line)
    {
        var step = Regex.Match(line, "^@step ([0-9]{1,3}) (.*)$");
        if (step.Success)
        {
            bar.Value = Math.Min(100, int.Parse(step.Groups[1].Value));
            status.Text = step.Groups[2].Value + "…";
        }
        else if (!line.StartsWith("@", StringComparison.Ordinal))
        {
            details.AppendLine(line);
        }
    }

    private void Post(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // 視窗已經關了
        }
    }

    private void Done(InstallResult result)
    {
        running = false;
        cancel.Enabled = install.Enabled = domain.Enabled = email.Enabled = true;
        bar.Visible = false;
        if (!result.Ok)
        {
            status.ForeColor = Color.Firebrick;
            status.Text = "沒有安裝成功。";
            install.Text = "重試";
            var tail = string.Join("\r\n", details.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).Reverse().Take(12).Reverse());
            MessageBox.Show(this, result.Message + (tail.Length > 0 ? "\r\n\r\n" + tail : string.Empty), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        ExitCode = 0;
        url = result.Url ?? string.Empty;
        var login = result.Login?.Split(' ');
        summary.Text = result.Message + "\r\n\r\n網址：" + url + "\r\n"
            + (login is { Length: 2 }
                ? "帳號：" + login[0] + "\r\n密碼：" + login[1] + "\r\n\r\n請先把密碼記下來，登入後可以在「帳戶」頁改成自己的。\r\n"
                : "帳號密碼和原本的一樣。\r\n")
            + "\r\n第一次安裝要一分鐘左右才會拿到正式的憑證，這之前瀏覽器會顯示不安全的警告。之後有新版會在凌晨自動更新。\r\n"
            + "登入之後，到每台電腦的 Myriagent「設定 → 多電腦同步」填上這個網址就能配對。";
        form.Visible = false;
        finish.Visible = true;
        status.Text = string.Empty;
        install.Text = "開啟網頁";
        cancel.Text = "關閉";
    }
}
