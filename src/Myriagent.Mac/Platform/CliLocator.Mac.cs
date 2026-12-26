using Myriagent.Agents;
using Myriagent.Core;

namespace Myriagent.Cli;

/// <summary>
/// Mac 上找 CLI。和 Windows 的差別：指令是資料夾裡的符號連結（沒有 .cmd 殼），連到哪裡就看得出是哪一種安裝——
/// Claude 原生：~/.local/bin/claude → ~/.local/share/claude/versions/2.1.358；
/// npm：前綴/bin/claude → 前綴/lib/node_modules/@anthropic-ai/claude-code/bin/claude.exe（Mac 的原生檔也叫這個名字）；
/// Homebrew 的 cask：/opt/homebrew/bin/claude → Caskroom（算「其他」，以 CLI 自己的 update 更新，它會說明要跑 brew）
/// </summary>
internal static partial class CliLocator
{
    /// <summary>npm 前綴底下放套件的資料夾</summary>
    internal const string NpmModulesFolder = "lib/node_modules";

    private const string CodexExecutableName = "codex";

    /// <summary>Homebrew（Apple 晶片、Intel）放指令的資料夾：不一定在 PATH 上（從 Finder 開的 app）</summary>
    private static readonly string[] HomebrewDirectories = ["/opt/homebrew/bin", "/usr/local/bin"];

    /// <summary>agy 官方安裝指令（install.sh）放執行檔的位置</summary>
    public static string AntigravityInstallDirectory => ClaudeNativeDirectory;

    private static string ManagedCodexBin => Path.Combine(AppPaths.ManagedCodexDirectory, "bin");

    public static List<string> GetSearchDirectories(AgentProvider provider)
    {
        IEnumerable<string> first = provider switch
        {
            // 四家的官方安裝程式都裝在使用者資料夾；codex 的 install.sh 也是 ~/.local/bin
            AgentProvider.Claude or AgentProvider.Codex or AgentProvider.Antigravity => [ClaudeNativeDirectory],
            AgentProvider.Grok => [GrokInstallDirectory],
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
        };
        return MergeSearchDirectories(
            first.Append(Environment.GetEnvironmentVariable("PATH")),
            HomebrewDirectories.Append(Path.Combine(UserProfile, ".npm-global", "bin")).Concat(provider == AgentProvider.Codex ? [ManagedCodexBin] : []),
            IsNetworkDrive);
    }

    public static CliInstallation? Locate(AgentProvider provider)
        => Resolve(provider, GetSearchDirectories(provider), File.Exists, LinkTarget, ClaudeNativeDirectory, ManagedCodexBin, FileLength);

    /// <summary>winget 只有 Windows 有</summary>
    public static string? LocateWinget() => null;

    /// <summary>找 npm（安裝或更新 npm 版 CLI 用）</summary>
    public static string? LocateNpm()
        => MergeSearchDirectories([Environment.GetEnvironmentVariable("PATH")], HomebrewDirectories, IsNetworkDrive)
            .Select(dir => Path.Combine(dir, "npm")).FirstOrDefault(File.Exists);

    /// <summary>純函式版本（測試用）：linkTarget 是符號連結的最終目的地（不是連結回 null）</summary>
    internal static CliInstallation? Resolve(
        AgentProvider provider,
        IReadOnlyList<string> directories,
        Func<string, bool> fileExists,
        Func<string, string?> linkTarget,
        string claudeNativeDirectory,
        string managedCodexBin,
        Func<string, long>? fileLength = null)
    {
        var name = provider switch
        {
            AgentProvider.Claude => "claude",
            AgentProvider.Codex => CodexExecutableName,
            AgentProvider.Antigravity => "agy",
            AgentProvider.Grok => "grok",
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
        };
        foreach (var dir in directories)
        {
            var path = Path.Combine(dir, name);
            if (!fileExists(path))
                continue;
            var target = linkTarget(path) ?? path;
            if (NpmPrefixOf(target) is { } prefix)
            {
                if (ResolveNpm(provider, path, target, prefix, directories, fileExists, fileLength) is { } npm)
                    return npm;
                continue;
            }
            var kind = provider switch
            {
                AgentProvider.Claude when SamePath(dir, claudeNativeDirectory) => CliInstallKind.Native,
                AgentProvider.Codex when SamePath(dir, managedCodexBin) => CliInstallKind.Managed,
                _ => CliInstallKind.Other,
            };
            // 執行的是連結本身：換版時連結改指新版，下一個程序自然用新的
            return new CliInstallation(provider, new AgentLauncher(path, []), kind, path) { NativeExecutable = path };
        }
        return null;
    }

    private static CliInstallation? ResolveNpm(AgentProvider provider, string shim, string target, string prefix, IReadOnlyList<string> directories,
        Func<string, bool> fileExists, Func<string, long>? fileLength)
    {
        if (!target.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            // 只有佔位腳本（postinstall 沒跑）：找下一個資料夾
            if ((fileLength?.Invoke(target) ?? long.MaxValue) < NpmNativeMinBytes)
                return null;
            return new CliInstallation(provider, new AgentLauncher(target, []), CliInstallKind.Npm, shim) { NativeExecutable = target, NpmPrefix = prefix };
        }
        var node = new[] { Path.Combine(prefix, "bin") }.Concat(directories).Select(d => Path.Combine(d, "node")).FirstOrDefault(fileExists);
        if (node == null)
            return null;
        var native = provider == AgentProvider.Codex ? CodexNativeExecutable(CodexNpmPackageRoot(prefix), fileExists) : target;
        return new CliInstallation(provider, new AgentLauncher(node, [target]), CliInstallKind.Npm, shim) { NativeExecutable = native, NpmPrefix = prefix };
    }

    /// <summary>npm 全域套件裡的檔 → 前綴；不是 npm 的回 null</summary>
    internal static string? NpmPrefixOf(string target)
    {
        var at = target.IndexOf($"/{NpmModulesFolder}/", StringComparison.Ordinal);
        return at > 0 ? target[..at] : null;
    }
}
