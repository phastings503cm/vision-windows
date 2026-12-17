using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>A chat's metadata travelling to Guardian and in a JSON export: reply footers, file edits and messages sent into a
/// running turn, in the shape Vision for macOS writes and reads (testAGuardianRoundTripKeepsFootersEditsAndSteering).</summary>
public sealed class ChatMetaTransferTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly GenerationStats Stats = new(7, true, 3, 1, 2);
    private static readonly FileEdit Edit = new(@"C:\x.cs", FileEditOperation.Modified, 2, 1);

    private static LogItemRow[] Rows() =>
    [
        new("g", 0, "user", "do it", null, null, null, false, At),
        new("g", 1, "user", "also this", null, null, null, false, At) { Steered = true },
        new("g", 2, "tool", "ok", "apply_patch", "", null, false, At) { Edits = [Edit] },
        new("g", 3, "assistant", "done", null, null, null, false, At) { Stats = Stats },
    ];

    [Fact]
    public void AGuardianRoundTripKeepsFootersEditsAndSteering()
    {
        var payload = GuardianChats.ToPayload("g", "G", null, Rows());
        var rows = JsonNode.Parse(payload)!["rows"]!.AsArray();
        Assert.True(rows[1]!["steered"]!.GetValue<bool>());
        Assert.Null(rows[0]!["steered"]);
        Assert.Equal("modified", rows[2]!["edits"]![0]!["operation"]!.GetValue<string>());
        Assert.Equal(7, rows[3]!["stats"]!["outputTokens"]!.GetValue<int>());
        Assert.Equal(2, rows[3]!["stats"]!["duration"]!.GetValue<double>());

        var back = GuardianChats.FromPayload(payload)!;
        Assert.Equal([false, true, false, false], back.Rows.Select(r => r.Steered));
        Assert.Equal([Edit], back.Rows[2].Edits!);
        Assert.Equal(Stats, back.Rows[3].Stats);
    }

    [Fact]
    public void AMacShapedPayloadBringsItsExtras()
    {
        var payload = """
            {"id":"m1","title":"Mac","rows":[
             {"kind":"user","text":"go","isError":false,"at":800000000},
             {"kind":"user","text":"and this","isError":false,"at":800000001,"steered":true},
             {"kind":"tool","text":"ok","toolName":"edit","argSummary":"a.swift","isError":false,"at":800000002,
              "edits":[{"path":"/r/a.swift","operation":"created","added":3,"removed":0}]},
             {"kind":"assistant","text":"done","isError":false,"at":800000003,
              "stats":{"outputTokens":412,"tokensReported":false,"tokensPerSecond":38.2,"timeToFirstToken":0.8,"duration":12.4}}]}
            """;
        var chat = GuardianChats.FromPayload(payload)!;
        Assert.True(chat.Rows[1].Steered);
        Assert.Equal([new FileEdit("/r/a.swift", FileEditOperation.Created, 3, 0)], chat.Rows[2].Edits!);
        Assert.Equal(new GenerationStats(412, false, 38.2, 0.8, 12.4), chat.Rows[3].Stats);
    }

    [Fact]
    public void AnExtraThatCantBeReadIsDroppedAndTheRowKept()
    {
        var payload = """
            {"id":"m2","title":"Odd","rows":[
             {"kind":"assistant","text":"done","isError":false,"at":800000003,"stats":{"outputTokens":"many"}},
             {"kind":"tool","text":"ok","toolName":"edit","isError":false,"at":800000004,"edits":"not a list"}]}
            """;
        var chat = GuardianChats.FromPayload(payload)!;
        Assert.Equal(["done", "ok"], chat.Rows.Select(r => r.Text));
        Assert.Null(chat.Rows[0].Stats);
        Assert.Null(chat.Rows[1].Edits);
    }

    [Fact]
    public void AnOlderPayloadWithoutExtrasStillImports()
    {
        var chat = GuardianChats.FromPayload("""{"id":"o","title":"Old","rows":[{"kind":"user","text":"hi","isError":false,"at":800000000}]}""")!;
        var row = Assert.Single(chat.Rows);
        Assert.False(row.Steered);
        Assert.Null(row.Stats);
        Assert.Null(row.Edits);
    }

    [Fact]
    public void ARowWithoutATimeTravelsAsTheMacsNoTime()
    {
        var payload = GuardianChats.ToPayload("t", "T", null, [new LogItemRow("t", 0, "user", "hi", null, null, null, false, TranscriptStamp.Unknown)]);
        Assert.Equal(-63_114_076_800, JsonNode.Parse(payload)!["rows"]![0]!["at"]!.GetValue<double>());
        Assert.Null(TranscriptStamp.Known(GuardianChats.FromPayload(payload)!.Rows[0].At));
        // A row with no time at all is never given the time it was read.
        var missing = GuardianChats.FromPayload("""{"id":"m","title":"M","rows":[{"kind":"user","text":"hi","isError":false}]}""")!;
        Assert.Null(TranscriptStamp.Known(missing.Rows[0].At));
    }

    [Fact]
    public void AJsonExportCarriesTheExtrasAndImportsThemAgain()
    {
        var session = new LogSession { Id = "g", Title = "G", UpdatedAt = At, StartedAt = At };
        var json = ChatExport.Json(session, Rows(), At);
        using (var doc = JsonDocument.Parse(json))
        {
            var rows = doc.RootElement.GetProperty("rows");
            Assert.True(rows[1].GetProperty("steered").GetBoolean());
            Assert.Equal(["argSummary", "at", "edits", "isError", "kind", "text", "toolName"], rows[2].EnumerateObject().Select(p => p.Name));
            Assert.Equal(7, rows[3].GetProperty("stats").GetProperty("outputTokens").GetInt32());
        }
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var back = Assert.Single(ChatExportFiles.ReadJson(stream, "g.json", default).Item1);
        Assert.Equal([false, true, false, false], back.Rows.Select(r => r.Steered));
        Assert.Equal([Edit], back.Rows[2].Edits!);
        Assert.Equal(Stats, back.Rows[3].Stats);

        // Restored into a log, the chat keeps them and starts at its first row.
        using var temp = new TempDirectory("vision-meta-export");
        var log = new ConversationLog(temp.Path);
        var id = ChatImporter.Write(log, back)!;
        var stored = new ConversationLog(temp.Path);
        Assert.Equal(At, stored.Session(id)!.StartedAt);
        Assert.Equal(Stats, stored.LoadItems(id)[3].Stats);
        Assert.True(stored.LoadItems(id)[1].Steered);
    }

    [Fact]
    public void TheMarkdownExportShowsTheFooterAndTheEdits()
    {
        var session = new LogSession { Id = "g", Title = "G", UpdatedAt = At };
        var markdown = ChatExport.Markdown(session, Rows(), At);
        Assert.Contains("_7 tokens · 3.0 tok/s · first token 1.0s · 2.0s_", markdown);
        Assert.Contains("- Edited `C:\\x.cs` (+2 −1)", markdown);
        Assert.Contains("(sent while the agent worked)", markdown);
        // A row stored without a time shows none.
        var timeless = ChatExport.Markdown(session, [new LogItemRow("g", 0, "user", "hi", null, null, null, false, TranscriptStamp.Unknown)]);
        Assert.Contains("**You**\n", timeless);
        Assert.DoesNotContain("0001", timeless);
    }
}
