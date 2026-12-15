using System.Text;

namespace Vision.Core.Tests;

/// <summary>One-time codes: the RFC 6238 and RFC 4226 test vectors, base32 (RFC 4648), and reading otpauth:// links.</summary>
public sealed class TotpTests
{
    private static readonly byte[] Sha1Seed = Encoding.ASCII.GetBytes("12345678901234567890");
    private static readonly byte[] Sha256Seed = Encoding.ASCII.GetBytes("12345678901234567890123456789012");
    private static readonly byte[] Sha512Seed = Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234");

    // RFC 6238 appendix B: 8 digits, 30-second steps.
    [Theory]
    [InlineData(59L, "94287082", "46119246", "90693936")]
    [InlineData(1111111109L, "07081804", "68084774", "25091201")]
    [InlineData(1111111111L, "14050471", "67062674", "99943326")]
    [InlineData(1234567890L, "89005924", "91819424", "93441116")]
    [InlineData(2000000000L, "69279037", "90698825", "38618901")]
    [InlineData(20000000000L, "65353130", "77737706", "47863826")]
    public void Rfc6238TestVectors(long unixTime, string sha1, string sha256, string sha512)
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(unixTime);
        Assert.Equal(sha1, new TotpSecret(Sha1Seed, TotpAlgorithm.Sha1, 8).CodeAt(at).Code);
        Assert.Equal(sha256, new TotpSecret(Sha256Seed, TotpAlgorithm.Sha256, 8).CodeAt(at).Code);
        Assert.Equal(sha512, new TotpSecret(Sha512Seed, TotpAlgorithm.Sha512, 8).CodeAt(at).Code);
    }

    [Fact]
    public void Rfc4226HotpTestVectors()
    {
        string[] expected = ["755224", "287082", "359152", "969429", "338314", "254676", "287922", "162583", "399871", "520489"];
        for (var counter = 0; counter < expected.Length; counter++)
            Assert.Equal(expected[counter], Totp.Hotp(Sha1Seed, counter, TotpAlgorithm.Sha1, 6));
    }

    [Fact]
    public void CodesLastTheirPeriodAndSayWhenTheyEnd()
    {
        var secret = new TotpSecret(Sha1Seed);
        var code = secret.CodeAt(DateTimeOffset.FromUnixTimeSeconds(59));
        Assert.Equal("287082", code.Code); // counter 1, six digits: the HOTP vector
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(30), code.ValidFrom);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(60), code.ValidUntil);
        Assert.Equal(1, code.SecondsLeft(DateTimeOffset.FromUnixTimeSeconds(59)));
        Assert.Equal(30, code.SecondsLeft(DateTimeOffset.FromUnixTimeSeconds(30)));
        Assert.Equal("287 082", code.Grouped);
        Assert.Equal(code.Code, secret.CodeAt(DateTimeOffset.FromUnixTimeSeconds(30)).Code);
        Assert.NotEqual(code.Code, secret.CodeAt(DateTimeOffset.FromUnixTimeSeconds(60)).Code);

        // A 60-second period counts in minutes.
        var minute = new TotpSecret(Sha1Seed, period: 60);
        Assert.Equal(Totp.Hotp(Sha1Seed, 2, TotpAlgorithm.Sha1, 6), minute.CodeAt(DateTimeOffset.FromUnixTimeSeconds(150)).Code);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY======")]
    [InlineData("fo", "MZXQ====")]
    [InlineData("foo", "MZXW6===")]
    [InlineData("foob", "MZXW6YQ=")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI======")]
    public void Base32MatchesRfc4648(string plain, string encoded)
    {
        Assert.True(Base32.TryDecode(encoded, out var bytes));
        Assert.Equal(plain, Encoding.ASCII.GetString(bytes));
        Assert.Equal(encoded.TrimEnd('='), Base32.Encode(Encoding.ASCII.GetBytes(plain)));
        // How sites print keys: lowercase, in groups, without padding.
        Assert.True(Base32.TryDecode(encoded.ToLowerInvariant().TrimEnd('=').Insert(Math.Min(4, encoded.TrimEnd('=').Length), " "), out var loose));
        Assert.Equal(bytes, loose);
    }

    [Fact]
    public void Base32RefusesOtherCharacters()
    {
        Assert.False(Base32.TryDecode("MZXW6YT1", out _)); // 1 isn't in the alphabet
        Assert.False(Base32.TryDecode("hunter2!", out _));
    }

    [Fact]
    public void ReadsAnOtpauthLink()
    {
        var key = Base32.Encode(Sha256Seed);
        var link = $"otpauth://totp/ACME%20Co:pat%40example.com?secret={key}&issuer=ACME%20Co&algorithm=SHA256&digits=8&period=30";
        Assert.True(TotpSecret.TryParse(link, out var secret, out var problem));
        Assert.Null(problem);
        Assert.Equal(TotpAlgorithm.Sha256, secret!.Algorithm);
        Assert.Equal(8, secret.Digits);
        Assert.Equal(30, secret.Period);
        Assert.Equal("ACME Co", secret.Issuer);
        Assert.Equal("pat@example.com", secret.Account);
        Assert.Equal("46119246", secret.CodeAt(DateTimeOffset.FromUnixTimeSeconds(59)).Code);
    }

    [Fact]
    public void LinksFallBackToTheUsualSettings()
    {
        // Google Authenticator's own example key.
        Assert.True(TotpSecret.TryParse("otpauth://totp/Example:alice@google.com?secret=JBSWY3DPEHPK3PXP&issuer=Example", out var secret, out _));
        Assert.Equal((TotpAlgorithm.Sha1, 6, 30), (secret!.Algorithm, secret.Digits, secret.Period));
        Assert.Equal(("Example", "alice@google.com"), (secret.Issuer, secret.Account));

        // Keeper writes the parameters in other orders and cases, sometimes with no label.
        Assert.True(TotpSecret.TryParse("OTPAUTH://TOTP/?period=60&digits=6&algorithm=sha512&secret=jbsw y3dp ehpk 3pxp", out var upper, out _));
        Assert.Equal((TotpAlgorithm.Sha512, 60), (upper!.Algorithm, upper.Period));
        Assert.Null(upper.Issuer);
        Assert.Null(upper.Account);

        // A bare base32 key, as a site prints it under the QR code.
        Assert.True(TotpSecret.TryParse("  jbsw y3dp ehpk 3pxp  ", out var bare, out _));
        Assert.Equal(6, bare!.Digits);
        Assert.Equal(secret.CodeAt(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)).Code, bare.CodeAt(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)).Code);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("not a key!", "isn't a one-time code secret")]
    [InlineData("otpauth://hotp/Example?secret=JBSWY3DPEHPK3PXP&counter=0", "HOTP")]
    [InlineData("otpauth://totp/Example?issuer=Example", "no usable secret")]
    [InlineData("otpauth://totp/Example?secret=JBSW1!", "no usable secret")]
    [InlineData("otpauth://totp/Example?secret=JBSWY3DPEHPK3PXP&algorithm=MD5", "MD5")]
    [InlineData("otpauth://totp/Example?secret=JBSWY3DPEHPK3PXP&digits=2", "digits")]
    [InlineData("otpauth://totp/Example?secret=JBSWY3DPEHPK3PXP&period=0", "period")]
    public void SaysWhyTextIsNotASecret(string text, string expected)
    {
        Assert.False(TotpSecret.TryParse(text, out var secret, out var problem));
        Assert.Null(secret);
        Assert.Contains(expected, problem);
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", problem);
    }

    [Fact]
    public void PrintingASecretNeverShowsTheKey()
    {
        Assert.True(TotpSecret.TryParse("otpauth://totp/X?secret=JBSWY3DPEHPK3PXP", out var secret, out _));
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", secret!.ToString());
        Assert.Equal("TOTP { Sha1, 6 digits, 30 s }", secret.ToString());
    }
}
