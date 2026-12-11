using Vision.Core;

namespace Vision.Core.Tests.Text;

/// <summary>Auto-correct has to be predictable: it fixes prose and never touches code, paths, flags or identifiers.</summary>
public sealed class AutoCorrectTests
{
    [Theory]
    [InlineData("teh build failed", "the build failed")]
    [InlineData("i need this", "I need this")]
    [InlineData("Please  fix this", "Please fix this")]
    [InlineData("done .", "done.")]
    [InlineData("i recieve teh mail", "I receive the mail")]
    [InlineData("i dont think thats right", "I don't think that's right")]
    public void Fixes_prose(string input, string expected) =>
        Assert.Equal(expected, AutoCorrect.Correct(input));

    [Fact]
    public void Fixes_the_same_word_twice()
    {
        var result = AutoCorrect.Apply("please fix the the build");
        Assert.Equal("please fix the build", result.Text);
        Assert.True(result.Changed);
    }

    [Theory]
    // Code the corrector must never touch.
    [InlineData("run `git status --porcelain` then look")]
    [InlineData("open C:\\work\\tools\\ecsq.ps1 and run it")]
    [InlineData("use /opt/vision/bin/x")]
    [InlineData("pass --no-build to dotnet")]
    [InlineData("see https://example.com/teh/path")]
    [InlineData("call getUserName and retry_count")]
    [InlineData("the value is 1.2.3.4 here")]
    [InlineData("set GWELECTRIC_FRESHDESK_API_KEY first")]
    public void Leaves_code_alone(string input) =>
        Assert.Equal(input, AutoCorrect.Correct(input));

    [Fact]
    public void Fixes_prose_but_not_the_code_around_it()
    {
        Assert.Equal("check the env var GWELECTRIC_FRESHDESK_API_KEY",
            AutoCorrect.Correct("check teh env var GWELECTRIC_FRESHDESK_API_KEY"));
    }

    [Fact]
    public void Leaves_a_fenced_block_alone()
    {
        const string input = "here:\n```\nteh  code\n```\ndone";
        Assert.Equal(input, AutoCorrect.Correct(input));
    }

    [Fact]
    public void Never_re_capitalises_a_command()
    {
        // A prompt often begins with a command; capitalising it would break it.
        Assert.Equal("git status", AutoCorrect.Correct("git status"));
        Assert.Equal("terraform apply", AutoCorrect.Correct("terraform apply"));
        Assert.Equal("dotnet build Vision.sln", AutoCorrect.Correct("dotnet build Vision.sln"));
    }

    [Fact]
    public void Correct_text_is_returned_unchanged()
    {
        const string input = "Please fix the build and tell me what broke.";
        var result = AutoCorrect.Apply(input);
        Assert.False(result.Changed);
        Assert.Same(input, result.Text);
        Assert.Equal("", result.Summary());
    }

    [Fact]
    public void Reports_what_it_changed()
    {
        var result = AutoCorrect.Apply("i recieve teh mail");
        Assert.Equal(3, result.Fixes.Count);
        Assert.Contains("I", result.Summary());
    }

    [Fact]
    public void Empty_and_null_are_safe()
    {
        Assert.Equal("", AutoCorrect.Correct(null));
        Assert.Equal("", AutoCorrect.Correct(""));
        Assert.False(AutoCorrect.Apply("").Changed);
    }

    [Fact]
    public void Handles_a_long_prompt_quickly()
    {
        var text = string.Concat(Enumerable.Repeat("teh quick brown fox jumps over the lazy dog. ", 5_000));
        var started = Environment.TickCount64;
        var corrected = AutoCorrect.Correct(text);
        var elapsed = Environment.TickCount64 - started;
        Assert.Contains("the quick brown fox", corrected);
        Assert.True(elapsed < 2_000, $"took {elapsed} ms");
    }

    [Fact]
    public void Does_not_touch_identifiers_with_capitals_inside()
    {
        Assert.Equal("iPhone is fine", AutoCorrect.Correct("iPhone is fine"));
        Assert.Equal("PowerShell stays", AutoCorrect.Correct("PowerShell stays"));
    }
}
