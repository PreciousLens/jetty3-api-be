using System.Security.Cryptography;

namespace Jetty3.Api.Services;

/// <summary>Time-based one-time codes (RFC 6238: SHA-1, 30 seconds, 6 digits) for contractor two-step sign-in,
/// compatible with Microsoft Authenticator, Google Authenticator and similar apps.</summary>
public static class Totp
{
    private const string B32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret()
    {
        var b = RandomNumberGenerator.GetBytes(20);
        var sb = new System.Text.StringBuilder();
        int buf = 0, bits = 0;
        foreach (var x in b) { buf = (buf << 8) | x; bits += 8; while (bits >= 5) { sb.Append(B32[(buf >> (bits - 5)) & 31]); bits -= 5; } }
        if (bits > 0) sb.Append(B32[(buf << (5 - bits)) & 31]);
        return sb.ToString();
    }

    private static byte[] Decode(string s)
    {
        s = s.Trim().TrimEnd('=').ToUpperInvariant().Replace(" ", "");
        var o = new List<byte>(); int buf = 0, bits = 0;
        foreach (var c in s) { var v = B32.IndexOf(c); if (v < 0) throw new FormatException("bad secret"); buf = (buf << 5) | v; bits += 5; if (bits >= 8) { o.Add((byte)((buf >> (bits - 8)) & 0xFF)); bits -= 8; } }
        return o.ToArray();
    }

    public static string Code(string secret, long step)
    {
        var msg = BitConverter.GetBytes(step); if (BitConverter.IsLittleEndian) Array.Reverse(msg);
        var h = HMACSHA1.HashData(Decode(secret), msg);
        var off = h[^1] & 0x0F;
        var bin = ((h[off] & 0x7F) << 24) | (h[off + 1] << 16) | (h[off + 2] << 8) | h[off + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    /// <summary>Accepts the current code and one step either side (clock drift). A code can't be used twice:
    /// the step it matched must be later than lastStep. Returns the matched step, or null.</summary>
    public static long? Verify(string secret, string code, long lastStep)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != 6) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        for (var d = -1; d <= 1; d++)
        {
            var st = now + d;
            if (st <= lastStep) continue;
            if (CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Code(secret, st)), System.Text.Encoding.ASCII.GetBytes(code))) return st;
        }
        return null;
    }

    public static string Uri(string issuer, string account, string secret) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}?secret={secret}&issuer={System.Uri.EscapeDataString(issuer)}&digits=6&period=30";
}
