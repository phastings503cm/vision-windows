using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Ported from BrowserCatalogTests.swift: the browser tools as models see them — names and schemas (the same as
/// Ludworks Browser's), and arguments as models send them.</summary>
public sealed class BrowserCatalogTests
{
    private static JsonObject Args(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string ErrorOf(string tool, string json) =>
        Assert.Throws<BrowserArgError>(() => BrowserCatalog.Coerce(tool, Args(json))).Message;

    // MARK: Specs

    [Fact]
    public void EveryToolHasAUniqueNameAndAValidSchema()
    {
        Assert.Equal(BrowserCatalog.Names.Count, BrowserCatalog.Names.Distinct().Count());
        Assert.Equal(24, BrowserCatalog.All.Count);
        foreach (var def in BrowserCatalog.All)
        {
            Assert.StartsWith("browser_", def.Name, StringComparison.Ordinal);
            Assert.NotEmpty(def.Description);
            using var schema = JsonDocument.Parse(def.Spec.Parameters);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
            var properties = schema.RootElement.GetProperty("properties");
            Assert.Equal(JsonValueKind.Object, properties.ValueKind);
            foreach (var name in def.Required) Assert.True(properties.TryGetProperty(name, out _), $"{def.Name} requires {name}");
            Assert.Equal(def.Required.Count > 0, schema.RootElement.TryGetProperty("required", out _));
            Assert.Equal(def.Name, def.Spec.Name);
        }
        // The names Ludworks Browser's agent tools have.
        foreach (var name in new[] { "browser_navigate", "browser_snapshot", "browser_click", "browser_type", "browser_fill_form",
                                     "browser_select_option", "browser_press_key", "browser_read", "browser_find", "browser_screenshot",
                                     "browser_wait_for", "browser_tabs", "browser_evaluate", "browser_console_messages", "browser_batch" })
            Assert.True(BrowserCatalog.IsBrowserTool(name), name);
        Assert.False(BrowserCatalog.IsBrowserTool("web_fetch"));
    }

    [Fact]
    public void TheToolsComeInLudworksBrowsersOrderWithTheirLimits()
    {
        Assert.Equal(BrowserCatalog.Navigate, BrowserCatalog.All[0].Name);
        Assert.Equal(BrowserCatalog.Batch, BrowserCatalog.All[^1].Name);
        Assert.Equal(90, BrowserCatalog.Get(BrowserCatalog.Navigate)!.TimeoutSeconds);
        Assert.Equal(150, BrowserCatalog.Get(BrowserCatalog.WaitFor)!.TimeoutSeconds);
        Assert.Equal(300, BrowserCatalog.Get(BrowserCatalog.Batch)!.TimeoutSeconds);
        Assert.Equal(60, BrowserCatalog.Get(BrowserCatalog.Click)!.TimeoutSeconds);
        Assert.True(BrowserCatalog.Get(BrowserCatalog.Snapshot)!.ReadOnly);
        Assert.False(BrowserCatalog.Get(BrowserCatalog.Click)!.ReadOnly);
        Assert.Equal("Open a page", BrowserCatalog.Get(BrowserCatalog.Navigate)!.Title);
    }

    [Fact]
    public void TheShorthandNameFindsTheTool()
    {
        Assert.Equal("browser_navigate", BrowserCatalog.Canonical("navigate"));
        Assert.Equal("browser_click", BrowserCatalog.Canonical(" browser_click "));
        Assert.Null(BrowserCatalog.Canonical("teleport"));
        Assert.Null(BrowserCatalog.Canonical(null));
    }

    // MARK: Arguments

    [Fact]
    public void ValuesSentAsTextBecomeTheirTypes()
    {
        var args = BrowserCatalog.Coerce(BrowserCatalog.Click, Args("""
            {"x":"12.5","y":3,"double":"true","button":"RIGHT","modifiers":"Control+Shift","ref":"","something":"ignored"}
            """));
        Assert.Equal(12.5, args.Num("x"));
        Assert.Equal(3, args.Int("y"));
        Assert.True(args.Flag("double"));
        Assert.Equal("right", args.Str("button"));
        Assert.Equal(["Control", "Shift"], args.Strings("modifiers"));
        Assert.Null(args["ref"]); // an empty string is not given
        Assert.Null(args["something"]); // unknown keys are left out
    }

    [Fact]
    public void IntegersAreCutAndBadValuesSaySo()
    {
        Assert.Equal(12, BrowserCatalog.Coerce(BrowserCatalog.Snapshot, Args("""{"max_chars":12.9}""")).Int("max_chars"));
        Assert.Equal("max_chars must be a number.", ErrorOf(BrowserCatalog.Snapshot, """{"max_chars":"lots"}"""));
        Assert.Equal("double must be true or false.", ErrorOf(BrowserCatalog.Click, """{"double":"maybe"}"""));
        Assert.Equal("filter must be one of: all, interactive.", ErrorOf(BrowserCatalog.Snapshot, """{"filter":"pretty"}"""));
        Assert.Equal("url is required.", ErrorOf(BrowserCatalog.Navigate, "{}"));
        Assert.Equal("Unknown tool browser_teleport.", ErrorOf("browser_teleport", "{}"));
    }

    [Fact]
    public void FlagsAndTextTakeWhatModelsSend()
    {
        var args = BrowserCatalog.Coerce(BrowserCatalog.Type, Args("""{"text":42,"clear":0,"submit":"Yes","slowly":"off"}"""));
        Assert.Equal("42", args.Str("text"));
        Assert.False(args.Bool("clear"));
        Assert.True(args.Flag("submit"));
        Assert.False(args.Flag("slowly"));
        Assert.Equal("true", BrowserCatalog.Coerce(BrowserCatalog.Type, Args("""{"text":true}""")).Str("text"));
        Assert.Equal("text must be text.", ErrorOf(BrowserCatalog.Type, """{"text":{"a":1}}"""));
        Assert.Equal("x must be a number.", ErrorOf(BrowserCatalog.Click, """{"x":true}"""));
        // Unbounded integers are read as at most ±10¹².
        Assert.Equal(1_000_000_000_000, BrowserCatalog.Coerce(BrowserCatalog.Snapshot, Args("""{"max_chars":1e30}""")).Int("max_chars"));
    }

    [Fact]
    public void ListsAndObjectsMayComeAsText()
    {
        Assert.Equal(["Red", "Blue"], BrowserCatalog.Coerce(BrowserCatalog.SelectOption, Args("""{"ref":"e1","values":"Red, Blue"}""")).Strings("values"));
        Assert.Equal(["Green"], BrowserCatalog.Coerce(BrowserCatalog.SelectOption, Args("""{"ref":"e1","values":"[\"Green\"]"}""")).Strings("values"));
        Assert.Equal(["Teal"], BrowserCatalog.Coerce(BrowserCatalog.SelectOption, Args("""{"ref":"e1","values":"Teal"}""")).Strings("values"));

        var form = BrowserCatalog.Coerce(BrowserCatalog.FillForm, Args("""{"fields":"[{\"ref\":\"e3\",\"value\":true}]"}"""));
        Assert.Equal("e3", form["fields"]![0]!["ref"]!.GetValue<string>());
        Assert.True(form["fields"]![0]!["value"]!.GetValue<bool>());
        Assert.Equal("fields[0].value is required.", ErrorOf(BrowserCatalog.FillForm, """{"fields":[{"ref":"e3"}]}"""));
        Assert.Equal("fields[0].ref is required.", ErrorOf(BrowserCatalog.FillForm, """{"fields":[{"ref":"","value":"x"}]}"""));
        Assert.Equal("fields must be a JSON array.", ErrorOf(BrowserCatalog.FillForm, """{"fields":"[oops"}"""));
        Assert.Equal("fields[0] must be a JSON object.", ErrorOf(BrowserCatalog.FillForm, """{"fields":["{oops"]}"""));

        var batch = BrowserCatalog.Coerce(BrowserCatalog.Batch, Args("""{"actions":[{"tool":"browser_click","args":"{\"ref\":\"e2\"}"}]}"""));
        Assert.Equal("browser_click", batch["actions"]![0]!["tool"]!.GetValue<string>());
    }

    [Fact]
    public void ALongListIsRefused()
    {
        var values = new JsonArray(Enumerable.Range(0, 501).Select(i => (JsonNode?)JsonValue.Create($"v{i}")).ToArray());
        var error = Assert.Throws<BrowserArgError>(() => BrowserCatalog.Coerce(BrowserCatalog.SelectOption, new JsonObject { ["ref"] = "e1", ["values"] = values }));
        Assert.Equal("values has too many items.", error.Message);
    }

    [Fact]
    public void TheArgumentsGoToLudworksBrowserAsOneObject()
    {
        var args = BrowserCatalog.Coerce(BrowserCatalog.Navigate, Args("""{"url":"example.com","tab":"2"}"""));
        Assert.Equal("""{"tab":2,"url":"example.com"}""", args.Json.ToJsonString());
        // Typed values arrive the same way (built in code rather than parsed).
        var typed = BrowserCatalog.Coerce(BrowserCatalog.Navigate, new JsonObject { ["url"] = "example.com", ["tab"] = 2 });
        Assert.Equal("""{"tab":2,"url":"example.com"}""", typed.Json.ToJsonString());
    }
}
