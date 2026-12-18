namespace Vision.Core.Tests;

/// <summary>The vault window's search (the Mac's 22e326e): sorted once, search text built once, filtering only per keystroke —
/// and the live code's ticks on whole seconds (0a02779).</summary>
public sealed class VaultSearchTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-vault-search");

    public void Dispose() => _dir.Dispose();

    private CredentialVault Vault()
    {
        var vault = new CredentialVault(_dir.Path, new MemoryBlobStore());
        vault.Add("stripe_test", "sk_test_123", VaultKind.ApiKey, "Stripe sandbox", ["payments"]);
        vault.Add("GITHUB_TOKEN", "ghp_abc", VaultKind.Token, "Push to the inventory repo", ["github", "ci"]);
        vault.Add("aws_prod", "aws-secret", VaultKind.ApiKey, "Production account", ["aws"], username: "deploy-bot");
        return vault;
    }

    [Fact]
    public void SearchWithNoWordsReturnsEverythingSorted()
    {
        var vault = Vault();
        Assert.Equal(["aws_prod", "GITHUB_TOKEN", "stripe_test"], vault.Search("").Select(e => e.Name));
        Assert.Equal(["aws_prod", "GITHUB_TOKEN", "stripe_test"], vault.Search("  , ").Select(e => e.Name));
        Assert.Empty(CredentialVault.SearchWords(" ,\t"));
        Assert.Equal(["stripe", "sandbox"], CredentialVault.SearchWords("Stripe, SANDBOX"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("stripe")]
    [InlineData("ci github")]
    [InlineData("DEPLOY-bot")]
    [InlineData("api key")]
    [InlineData("nothing-matches")]
    public void FilteringTheSortedListMatchesSearch(string query)
    {
        var vault = Vault();
        var sorted = vault.All;
        var haystacks = sorted.Select(e => e.Haystack).ToList();
        Assert.Equal(vault.Search(query).Select(e => e.Name), CredentialVault.Filter(sorted, haystacks, query).Select(e => e.Name));
    }

    [Fact]
    public void AnEmptyQueryFiltersNothingAway()
    {
        var vault = Vault();
        var sorted = vault.All;
        Assert.Same(sorted, CredentialVault.Filter(sorted, sorted.Select(e => e.Haystack).ToList(), "   "));
    }

    [Theory]
    [InlineData(0, 1005)]
    [InlineData(1, 1004)]
    [InlineData(500, 505)]
    [InlineData(999, 6)]
    public void ALiveCodeTicksJustAfterEachWholeSecond(int millisecond, int expected)
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 29, millisecond, TimeSpan.Zero);
        var wait = CodeTicks.UntilNextSecond(now);
        Assert.Equal(expected, wait.TotalMilliseconds);
        Assert.Equal(CodeTicks.MarginMilliseconds, (now + wait).Millisecond);
    }
}
