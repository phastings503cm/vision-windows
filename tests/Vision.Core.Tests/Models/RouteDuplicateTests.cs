namespace Vision.Core.Tests;

/// <summary>Duplicating a route: every setting carried over, a name (and so an identity) of its own, no roles, no key on it.
/// The same cases as RouteDuplicateTests.swift in Vision for macOS.</summary>
public sealed class RouteDuplicateTests
{
    private static ProviderProfile Full() => new(ProviderKind.OpenAICompat, "Fireworks AI", "https://api.fireworks.ai/inference/v1", "accounts/fireworks/models/glm-5p3")
    {
        ApiKey = "fw_secret", Temperature = 0.4, MaxOutputTokens = 8_000, ContextWindow = 524_288,
        CustomHeaders = new Dictionary<string, string> { ["X-Org"] = "acme" }, ReasoningEffort = "high", Vision = false,
        SubagentWorker = true, SubagentParallel = 3, PinnedCertificate = "3A:9F", Enabled = false, Backup = true, IsPrivate = true,
        InteractiveOnly = true, PlanTier = "ultra",
    };

    [Fact]
    public void EverySettingIsCarriedOverUnderANewName()
    {
        var original = Full();
        var copy = original.Duplicate([original]);
        Assert.Equal("Fireworks AI copy", copy.Name);
        Assert.NotEqual(original.RouteId, copy.RouteId);
        Assert.Equal(original.Kind, copy.Kind);
        Assert.Equal(original.BaseUrl, copy.BaseUrl);
        Assert.Equal(original.Model, copy.Model);
        Assert.Equal(0.4, copy.Temperature);
        Assert.Equal(8_000, copy.MaxOutputTokens);
        Assert.Equal(524_288, copy.ContextWindow);
        Assert.Equal(new Dictionary<string, string> { ["X-Org"] = "acme" }, copy.CustomHeaders);
        Assert.NotSame(original.CustomHeaders, copy.CustomHeaders); // its own headers, to change without touching the original's
        Assert.Equal(ThinkingLevel.High, copy.Thinking);
        Assert.False(copy.Vision);
        Assert.Equal(3, copy.SubagentParallel);
        Assert.Equal("3A:9F", copy.PinnedCertificate);
        Assert.True(copy.IsPrivate);       // an explicit privacy choice is kept
        Assert.True(copy.InteractiveOnly); // the plan's terms still apply
        Assert.Equal("ultra", copy.PlanTier); // the same account, so the same membership
        Assert.Equal("Fireworks AI", original.Name); // the original is untouched
        Assert.True(original.SubagentWorker);
    }

    [Fact]
    public void TheCopyStartsLikeANewRouteWithoutRolesOrKey()
    {
        var copy = Full().Duplicate([]);
        Assert.Null(copy.ApiKey); // the key lives in Credential Manager, copied there separately
        Assert.True(copy.IsEnabled);
        Assert.Null(copy.Enabled);
        Assert.False(copy.SubagentWorker);
        Assert.False(copy.IsBackup);
        Assert.Null(copy.Backup);
    }

    [Fact]
    public void BedrockKeepsItsProfileAndRegion()
    {
        var bedrock = new ProviderProfile(ProviderKind.Bedrock, "Bedrock", "https://bedrock-runtime.us-east-1.amazonaws.com", "us.anthropic.claude")
        {
            AwsProfile = "vision-bedrock", AwsRegion = "us-east-1",
        };
        var copy = bedrock.Duplicate([bedrock]);
        Assert.Equal("vision-bedrock", copy.AwsProfile);
        Assert.Equal("us-east-1", copy.AwsRegion);
        Assert.False(copy.IsPrivateRoute);
    }

    [Fact]
    public void NamesAreUniqueAndACopyOfACopyCountsOn()
    {
        var spark = new ProviderProfile(ProviderKind.OpenAICompat, "Spark", "http://spark.local:8002/v1", "m");
        var routes = new List<ProviderProfile> { spark };
        var names = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var copy = spark.Duplicate(routes);
            routes.Add(copy);
            names.Add(copy.Name);
        }
        Assert.Equal(["Spark copy", "Spark copy 2", "Spark copy 3"], names);
        Assert.Equal(routes.Count, routes.Select(r => r.RouteId).Distinct().Count());
        Assert.Equal("Spark copy 4", routes[2].Duplicate(routes).Name); // not "Spark copy 2 copy"
        // A name taken by a route with another model still counts as taken, whatever its case.
        var other = new ProviderProfile(ProviderKind.OpenAICompat, "box COPY", "http://b.local/v1", "other");
        Assert.Equal("Box copy 2", RouteDuplicate.CopyName("Box", [other]));
        Assert.Equal("Copy", RouteDuplicate.CopyName("  ", []));
        Assert.Equal("Spark copy", RouteDuplicate.CopyName("  Spark  ", []));
    }
}
