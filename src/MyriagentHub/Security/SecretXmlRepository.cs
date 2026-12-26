using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace MyriagentHub.Security;

/// <summary>
/// ASP.NET Core Data Protection 的金鑰環（登入 cookie、工作階段票證）在 Mac 上的存放：一把金鑰一個檔，內容以 <see cref="SecretFiles"/> 加密、只有服務帳號讀得到。
/// Windows 用內建的檔案存放加 DPAPI。不用 IXmlEncryptor：它把解密型別的完整名稱（含組件版本）寫進金鑰檔，每次換版組件版本都不同，退回前一版時就載入不到
/// </summary>
internal sealed class SecretXmlRepository(string directory, ILogger<SecretXmlRepository> log) : IXmlRepository
{
    internal const string Purpose = "data-protection-key";

    internal const string Extension = ".xml.sec";

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var elements = new List<XElement>();
        if (!Directory.Exists(directory))
            return elements;
        foreach (var file in Directory.EnumerateFiles(directory, "*" + Extension).Order(StringComparer.Ordinal))
        {
            try
            {
                elements.Add(XElement.Parse(Encoding.UTF8.GetString(SecretFiles.Unprotect(File.ReadAllBytes(file), Purpose))));
            }
            catch (Exception ex) when (ex is CryptographicException or System.Xml.XmlException)
            {
                // 換了電腦、檔案壞了：這把金鑰不能用，之前的登入要重新登入；其他金鑰照樣載入
                log.LogWarning(ex, "登入用的金鑰檔解不開：{File}", file);
            }
        }
        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        var name = new string([.. (friendlyName ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        if (name.Length is 0 or > 100)
            name = Guid.NewGuid().ToString("N");
        SecretFiles.WriteProtected(Path.Combine(directory, name + Extension), Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting)), Purpose);
    }
}
