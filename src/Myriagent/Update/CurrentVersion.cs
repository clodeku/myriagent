#if !MACOS
namespace Myriagent.Update;

/// <summary>
/// 「目前的版本」指到哪一版：Windows 是安裝位置的 <c>current</c> junction。Mac 是「應用程式」裡的 app 包本身，換版是原子互換
/// （src/Myriagent.Mac/Platform/Install.Mac.cs 的同名類別）——換版的程式一律經這裡，不要直接用 <see cref="Junction"/>
/// </summary>
internal static class CurrentVersion
{
    /// <summary>目前那一版的資料夾（versions\\{release}）；還沒安裝回 null</summary>
    public static string? GetTarget(InstallLayout layout) => Junction.GetTarget(layout.Current);

    public static bool Exists(InstallLayout layout) => Junction.IsJunction(layout.Current);

    public static void Create(InstallLayout layout, string target) => Junction.Create(layout.Current, target);

    /// <summary>換到另一版（單一一次系統呼叫；失敗時仍指著原本的）</summary>
    public static void Retarget(InstallLayout layout, string target) => Junction.Retarget(layout.Current, target);
}
#endif
