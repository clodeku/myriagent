using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MyriagentHub.Audit;

/// <summary>稽核列中參與雜湊的內容（不含 seq：順序由 prev_hash 的鏈結保證，刪列、改列、調換順序都會斷鏈）</summary>
internal readonly record struct AuditContent(
    long At,
    string ActorType,
    string? ActorId,
    string? Ip,
    string Action,
    string? Target,
    string Outcome,
    string? Detail);

/// <summary>驗證時讀到的一列</summary>
internal readonly record struct AuditChainRow(long Seq, AuditContent Content, byte[] PrevHash, byte[] Hash);

/// <summary>雜湊鏈驗證結果。Partial：只驗了最後一段（啟動時；整條鏈在每日維護驗）</summary>
internal sealed record AuditVerification(bool Ok, long Checked, long LastSeq, long? BrokenAtSeq, string? Reason, long VerifiedAt, bool Partial = false);

/// <summary>
/// 稽核雜湊鏈（8.14、SEC-17）：hash = SHA-256(prev_hash ‖ 正規化列內容)。
/// 正規化：版本位元組 0x01、prev_hash（32 位元組）、at（8 位元組 big-endian）、
/// 其餘欄位依序以「4 位元組 big-endian 長度＋UTF-8」寫入，null 寫成長度 0xFFFFFFFF——欄位邊界明確，沒有拼接歧義。
/// </summary>
internal static class AuditRules
{
    public const int HashLength = 32;
    private const byte FormatVersion = 1;

    /// <summary>第一列的 prev_hash（32 個 0）；每次回傳新陣列，呼叫端改了也不影響別人</summary>
    public static byte[] GenesisHash() => new byte[HashLength];

    public static byte[] ComputeHash(byte[] prevHash, AuditContent content)
    {
        if (prevHash.Length != HashLength)
            throw new ArgumentException("prev_hash 必須是 32 位元組", nameof(prevHash));
        using var buffer = new MemoryStream(256);
        buffer.WriteByte(FormatVersion);
        buffer.Write(prevHash);
        Span<byte> at = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(at, content.At);
        buffer.Write(at);
        WriteField(buffer, content.ActorType);
        WriteField(buffer, content.ActorId);
        WriteField(buffer, content.Ip);
        WriteField(buffer, content.Action);
        WriteField(buffer, content.Target);
        WriteField(buffer, content.Outcome);
        WriteField(buffer, content.Detail);
        return SHA256.HashData(buffer.ToArray());
    }

    /// <summary>
    /// 依 seq 遞增驗證整條鏈。<paramref name="anchorPrevHash"/>：保留期清除舊列後，第一列應有的 prev_hash（沒有清除過就是 genesis）。
    /// 回傳第一個斷掉的 seq 與原因。
    /// </summary>
    public static AuditVerification Verify(IEnumerable<AuditChainRow> rowsInSeqOrder, byte[] anchorPrevHash, long verifiedAt)
    {
        var verifier = new AuditChainVerifier(anchorPrevHash);
        foreach (var row in rowsInSeqOrder)
        {
            if (!verifier.Add(row))
                break;
        }
        return verifier.Result(verifiedAt);
    }

    private static void WriteField(Stream buffer, string? value)
    {
        Span<byte> length = stackalloc byte[4];
        if (value is null)
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, uint.MaxValue);
            buffer.Write(length);
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(value);
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        buffer.Write(length);
        buffer.Write(bytes);
    }
}

/// <summary>
/// 逐列驗證雜湊鏈（一次給一列，不必把整條鏈留在記憶體：稽核用久了有十幾萬列、detail 上億字，
/// 以前整條讀成一個清單再驗，每日維護時記憶體會超過 GC 的上限）
/// </summary>
internal sealed class AuditChainVerifier(byte[] anchorPrevHash)
{
    private byte[] expectedPrev = anchorPrevHash;
    private long checkedCount;
    private long lastSeq;
    private (long Seq, string Reason)? broken;

    /// <summary>驗下一列（seq 遞增）；斷了回 false，之後的列不再看</summary>
    public bool Add(AuditChainRow row)
    {
        if (broken is not null)
            return false;
        if (row.Seq <= lastSeq)
            broken = (row.Seq, "seq 沒有遞增");
        else if (!CryptographicOperations.FixedTimeEquals(row.PrevHash, expectedPrev))
            broken = (row.Seq, checkedCount == 0 ? "第一列的 prev_hash 與錨點不符（開頭的列被刪除或錨點被改）" : "prev_hash 與上一列的 hash 不符（中間的列被刪除、插入或調換）");
        else if (!CryptographicOperations.FixedTimeEquals(row.Hash, AuditRules.ComputeHash(row.PrevHash, row.Content)))
            broken = (row.Seq, "內容與 hash 不符（列被修改）");
        if (broken is not null)
            return false;
        expectedPrev = row.Hash;
        lastSeq = row.Seq;
        checkedCount++;
        return true;
    }

    public AuditVerification Result(long verifiedAt, bool partial = false)
        => broken is { } b
            ? new AuditVerification(false, checkedCount, lastSeq, b.Seq, b.Reason, verifiedAt, partial)
            : new AuditVerification(true, checkedCount, lastSeq, null, null, verifiedAt, partial);
}
