using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vision.Core;

// MARK: - One-time codes (TOTP)
//
// The six-digit codes an authenticator app shows for two-factor sign-in (RFC 6238). The vault keeps the
// secret behind them — usually an otpauth:// link, the text inside the QR code a site shows — encrypted like
// any password, and works out the current code when it is asked for one.

/// <summary>The hash a one-time code is made with.</summary>
public enum TotpAlgorithm { Sha1, Sha256, Sha512 }

/// <summary>One code and the moments it starts and stops being accepted.</summary>
public readonly record struct TotpCode(string Code, DateTimeOffset ValidFrom, DateTimeOffset ValidUntil)
{
    /// <summary>Whole seconds left at <paramref name="now"/> (at least 1 while the code is current).</summary>
    public int SecondsLeft(DateTimeOffset now) => Math.Max(0, (int)Math.Ceiling((ValidUntil - now).TotalSeconds));

    /// <summary>"123 456" — split in half for reading aloud; an odd length keeps the longer half first.</summary>
    public string Grouped => Code.Length < 6 ? Code : Code[..((Code.Length + 1) / 2)] + " " + Code[((Code.Length + 1) / 2)..];
}

/// <summary>A one-time code secret: the key and how codes are made from it. Read one from an otpauth:// link
/// or a bare base32 key with <see cref="TryParse"/>. Printing it never shows the key.</summary>
public sealed class TotpSecret
{
    public const int DefaultDigits = 6;
    public const int DefaultPeriod = 30;

    private readonly byte[] _key;

    public TotpSecret(byte[] key, TotpAlgorithm algorithm = TotpAlgorithm.Sha1, int digits = DefaultDigits, int period = DefaultPeriod,
                      string? issuer = null, string? account = null)
    {
        if (key.Length == 0) throw new ArgumentException("The key is empty.", nameof(key));
        if (digits is < 4 or > 10) throw new ArgumentOutOfRangeException(nameof(digits));
        if (period is < 1 or > 86_400) throw new ArgumentOutOfRangeException(nameof(period));
        _key = [.. key];
        Algorithm = algorithm;
        Digits = digits;
        Period = period;
        Issuer = issuer;
        Account = account;
    }

    public TotpAlgorithm Algorithm { get; }
    public int Digits { get; }
    /// <summary>Seconds each code lasts.</summary>
    public int Period { get; }
    /// <summary>Who the code is for ("GitHub"), when the link says.</summary>
    public string? Issuer { get; }
    /// <summary>The account it signs in ("pat@example.com"), when the link says.</summary>
    public string? Account { get; }

    /// <summary>The code current at <paramref name="time"/>.</summary>
    public TotpCode CodeAt(DateTimeOffset time)
    {
        var seconds = Math.Max(0, time.ToUnixTimeSeconds());
        var counter = seconds / Period;
        var start = DateTimeOffset.FromUnixTimeSeconds(counter * Period);
        return new TotpCode(Totp.Hotp(_key, counter, Algorithm, Digits), start, start.AddSeconds(Period));
    }

    /// <summary>Read an otpauth://totp/… link, or a bare base32 key (spaces and dashes allowed) with the usual
    /// settings — 6 digits, 30 seconds, SHA-1. <paramref name="problem"/> says, in words for the user, why
    /// <paramref name="text"/> isn't one; it never repeats the text.</summary>
    public static bool TryParse(string? text, out TotpSecret? secret, out string? problem)
    {
        secret = null;
        problem = null;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            problem = "The one-time code secret is empty.";
            return false;
        }
        if (!trimmed.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Base32.TryDecode(trimmed, out var bare) || bare.Length == 0)
            {
                problem = "That isn't a one-time code secret — paste the otpauth:// link or the base32 key the site showed.";
                return false;
            }
            secret = new TotpSecret(bare);
            return true;
        }
        return TryParseLink(trimmed, out secret, out problem);
    }

    private static bool TryParseLink(string link, out TotpSecret? secret, out string? problem)
    {
        secret = null;
        problem = null;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || !uri.Scheme.Equals("otpauth", StringComparison.OrdinalIgnoreCase))
        {
            problem = "The otpauth:// link couldn't be read.";
            return false;
        }
        if (uri.Host.Equals("hotp", StringComparison.OrdinalIgnoreCase))
        {
            problem = "Counter-based codes (HOTP) aren't supported — only time-based ones.";
            return false;
        }
        if (!uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase))
        {
            problem = "The otpauth:// link isn't for a time-based code.";
            return false;
        }
        var query = Query(uri.Query);
        if (!query.TryGetValue("secret", out var encoded) || !Base32.TryDecode(encoded, out var key) || key.Length == 0)
        {
            problem = "The otpauth:// link has no usable secret.";
            return false;
        }
        var algorithm = TotpAlgorithm.Sha1;
        if (query.TryGetValue("algorithm", out var name))
        {
            switch (name.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant())
            {
                case "SHA1": algorithm = TotpAlgorithm.Sha1; break;
                case "SHA256": algorithm = TotpAlgorithm.Sha256; break;
                case "SHA512": algorithm = TotpAlgorithm.Sha512; break;
                default:
                    problem = $"The otpauth:// link asks for {name}; only SHA1, SHA256 and SHA512 are supported.";
                    return false;
            }
        }
        var digits = DefaultDigits;
        if (query.TryGetValue("digits", out var d) && (!int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out digits) || digits is < 4 or > 10))
        {
            problem = "The otpauth:// link asks for an unusual number of digits.";
            return false;
        }
        var period = DefaultPeriod;
        if (query.TryGetValue("period", out var p) && (!int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out period) || period is < 1 or > 86_400))
        {
            problem = "The otpauth:// link asks for an unusual code period.";
            return false;
        }
        // The label is "Issuer:account" or just "account"; an issuer parameter wins over the label's.
        var label = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        string? issuer = null, account = null;
        if (label.Length > 0)
        {
            var colon = label.IndexOf(':');
            if (colon >= 0)
            {
                issuer = label[..colon].Trim();
                account = label[(colon + 1)..].Trim();
            }
            else
            {
                account = label.Trim();
            }
        }
        if (query.TryGetValue("issuer", out var named) && named.Trim().Length > 0) issuer = named.Trim();
        secret = new TotpSecret(key, algorithm, digits, period, NilIfEmpty(issuer), NilIfEmpty(account));
        return true;
    }

    private static string? NilIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>The query's parameters, names lowercased; the first of a repeated name wins.</summary>
    private static Dictionary<string, string> Query(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]).ToLowerInvariant();
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result.TryAdd(key, value);
        }
        return result;
    }

    // Never print the key (debugger views, test failures and logs).
    public override string ToString() => $"TOTP {{ {Algorithm}, {Digits} digits, {Period} s }}";
}

/// <summary>The arithmetic of RFC 4226 (HOTP) and RFC 6238 (TOTP).</summary>
public static class Totp
{
    /// <summary>The code for <paramref name="counter"/>: HMAC the big-endian counter, take 31 bits at the offset
    /// the last nibble names, keep the last <paramref name="digits"/> decimal digits.</summary>
    public static string Hotp(byte[] key, long counter, TotpAlgorithm algorithm, int digits)
    {
        Span<byte> message = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(message, counter);
        var hash = algorithm switch
        {
            TotpAlgorithm.Sha256 => HMACSHA256.HashData(key, message),
            TotpAlgorithm.Sha512 => HMACSHA512.HashData(key, message),
            _ => HMACSHA1.HashData(key, message),
        };
        var offset = hash[^1] & 0x0F;
        long binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        var code = binary % (long)Math.Pow(10, digits);
        return code.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }
}

/// <summary>RFC 4648 base32, as one-time code keys are written: case, spaces, dashes and padding don't matter.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = [];
        var output = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            if (c is ' ' or '-' or '=' or '\t') continue;
            var value = Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (value < 0) return false;
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }
        bytes = [.. output];
        return true;
    }

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Alphabet[(buffer >> bits) & 0x1F]);
            }
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) text.Append(Alphabet[(buffer << (5 - bits)) & 0x1F]);
        return text.ToString();
    }
}
