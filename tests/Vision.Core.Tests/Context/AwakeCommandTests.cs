namespace Vision.Core.Tests;

/// <summary>/awake (Vision for macOS 0.24's KeepComputerAwakeTests.testSlashCommandParses): show or set Keep computer awake.</summary>
public sealed class AwakeCommandTests
{
    [Fact]
    public void SlashCommandParses()
    {
        Assert.Equal(new SlashCommand.Awake("on"), SlashCommand.Parse("/awake on"));
        Assert.Equal(new SlashCommand.Awake(null), SlashCommand.Parse("/awake"));
        Assert.Equal(new SlashCommand.Awake("display"), SlashCommand.Parse("/caffeinate display"));
        Assert.Equal(new SlashCommand.Awake("off"), SlashCommand.Parse("/keep-awake off"));
    }

    [Fact]
    public void TheHelpListHasIt() =>
        Assert.Contains(SlashCommand.Catalog, c => c.Usage == "/awake [on|off|display]");
}
