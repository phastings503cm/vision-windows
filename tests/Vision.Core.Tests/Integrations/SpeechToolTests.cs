using static Vision.Core.Tests.IntegrationTests.IntegrationTesting;
using Answer = Vision.Core.Tests.IntegrationTests.IntegrationStub.Answer;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>elevenlabs_speech: an .mp3 in the project without asking, a question outside it or in Plan mode (and nothing sent
/// when the answer is no), where to add a key, and a voice looked up by name. Vision for macOS's IntegrationsTests,
/// speech tool part.</summary>
public sealed class SpeechToolTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-speech-tool");

    public void Dispose() => _root.Dispose();

    private static string Args(object value) => Vision.Core.Tests.Args.Json(value);

    [Fact]
    public async Task SavesAnMp3InTheProjectWithoutAsking()
    {
        byte[] audio = [0x49, 0x44, 0x33, 0x04, 0x00, 0x01, 0x02];
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/text-to-speech/OZ0L6eISlOejga3XjDFt"] = [Answer.Bytes(audio, "audio/mpeg")],
        });
        var tool = new ElevenLabsSpeechTool(Keys(), () => new SpeechDefaults("OZ0L6eISlOejga3XjDFt", "Talia", "eleven_v4"), stub.Handler);
        var asked = new AskLog();
        var result = await tool.ExecuteAsync(Args(new { text = "Welcome to the game!" }), ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, asked), CancellationToken.None);

        var file = _root["generated/audio/welcome-to-the-game.mp3"];
        Assert.True(File.Exists(file), result.Output);
        Assert.Equal(audio, File.ReadAllBytes(file));
        Assert.Contains(Path.Combine("generated", "audio", "welcome-to-the-game.mp3"), result.Output, StringComparison.Ordinal);
        Assert.Contains("voice Talia", result.Output, StringComparison.Ordinal);
        Assert.Contains("model eleven_v4", result.Output, StringComparison.Ordinal);
        Assert.Equal(["welcome-to-the-game.mp3"], result.Files.Select(f => Path.GetFileName(f.Path)));
        Assert.Equal(FileChangeKind.Created, result.Files.Single().Kind);
        Assert.Empty(asked.All); // a write inside the project doesn't ask
        var request = stub.Requests.Single();
        Assert.Equal(ElevenKey, request.Headers["xi-api-key"]);
        Assert.Equal("eleven_v4", (string?)IntegrationStub.Body(request)["model_id"]);
        Assert.Equal("Welcome to the game!", (string?)IntegrationStub.Body(request)["text"]);
        NoKeyAnywhere(result.Output);

        // Again: the first file is kept, the second gets a number.
        var again = await tool.ExecuteAsync(Args(new { text = "Welcome to the game!" }), ContextFor(_root.Path, PermissionPreset.WorkspaceWrite), CancellationToken.None);
        Assert.Contains("welcome-to-the-game-2.mp3", again.Output, StringComparison.Ordinal);
        Assert.Equal(audio, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task AsksInPlanModeAndOutsideTheProject()
    {
        var stub = new IntegrationStub();
        var tool = new ElevenLabsSpeechTool(Keys(), handler: stub.Handler);
        var asked = new AskLog(allow: false);
        var elsewhere = Path.Combine(Path.GetTempPath(), $"elsewhere-{Guid.NewGuid():N}", "hi.mp3");
        var result = await tool.ExecuteAsync(Args(new { text = "Hi", path = elsewhere }), ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, asked), CancellationToken.None);
        Assert.StartsWith("Error: the user declined", result.Output, StringComparison.Ordinal);
        var question = Assert.Single(asked.All);
        Assert.Equal("elevenlabs_speech", question.Name);
        Assert.StartsWith("elevenlabs-", question.Id, StringComparison.Ordinal);
        Assert.Contains("ElevenLabs quota", question.Detail, StringComparison.Ordinal);
        Assert.Contains("voice Eldrin", question.Detail, StringComparison.Ordinal); // nobody chose one: the fallback
        Assert.Contains(elsewhere, question.Detail, StringComparison.Ordinal);
        Assert.Empty(stub.Requests); // nothing is sent when the user says no
        Assert.False(Directory.Exists(Path.GetDirectoryName(elsewhere)));

        var planAsked = new AskLog(allow: false);
        await tool.ExecuteAsync(Args(new { text = "Hi" }), ContextFor(_root.Path, PermissionPreset.Plan, planAsked), CancellationToken.None);
        Assert.Single(planAsked.All); // plan mode asks before writing anything
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task WithoutAKeySaysWhereToAddOne()
    {
        var result = await new ElevenLabsSpeechTool(Keys(eleven: false)).ExecuteAsync(Args(new { text = "Hi" }), ContextFor(_root.Path, PermissionPreset.FullAccess),
            CancellationToken.None);
        Assert.Equal("Error: no ElevenLabs key is saved. Ask the user to add one in Settings › Integrations.", result.Output);
    }

    [Fact]
    public async Task LooksAVoiceUpByName()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v2/voices"] = [Answer.Json(200, """{"voices":[{"voice_id":"g7LVvkPWALzPxOQbF6OE","name":"Jade"},{"voice_id":"x","name":"Orion Deep"}],"has_more":false}""")],
            ["api.elevenlabs.io/v1/text-to-speech/g7LVvkPWALzPxOQbF6OE"] = [Answer.Bytes([1, 2, 3], "audio/mpeg")],
            ["api.elevenlabs.io/v1/text-to-speech/x"] = [Answer.Bytes([4, 5, 6], "audio/mpeg")],
        });
        var tool = new ElevenLabsSpeechTool(Keys(), handler: stub.Handler);
        var result = await tool.ExecuteAsync(Args(new { text = "Hello", voice = "jade" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.Contains("voice Jade", result.Output, StringComparison.Ordinal);
        Assert.True(ElevenLabsSpeechTool.LooksLikeVoiceId("6WwXjDDEMyNmFG95zycZ"));
        Assert.False(ElevenLabsSpeechTool.LooksLikeVoiceId("Jade"));
        Assert.False(ElevenLabsSpeechTool.LooksLikeVoiceId("abcdefghijklmnopqrst")); // no digit, no capital

        var missing = await tool.ExecuteAsync(Args(new { text = "Hello", voice = "Brunhilde" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.Equal("Error: no voice called “Brunhilde”. Some of the account's voices: Jade, Orion Deep.", missing.Output);
        var part = await tool.ExecuteAsync(Args(new { text = "Hello", voice = "deep" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.Contains("voice Orion Deep", part.Output, StringComparison.Ordinal); // then a name that contains it
    }

    [Fact]
    public async Task ListsTheAccountsVoices()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v2/voices"] = [Answer.Json(200, """{"voices":[{"voice_id":"a1","name":"Jade","category":"cloned"},{"voice_id":"b2","name":"Kai"}],"has_more":false}""")],
        });
        var tool = new ElevenLabsSpeechTool(Keys(), handler: stub.Handler);
        var result = await tool.ExecuteAsync(Args(new { voices = true }), ContextFor(_root.Path, PermissionPreset.Plan), CancellationToken.None);
        Assert.Equal("2 voices:\n- Jade (id a1, cloned)\n- Kai (id b2)", result.Output);
    }

    [Fact]
    public async Task RefusesTextTooLongForTheModelAndNoText()
    {
        var stub = new IntegrationStub();
        var tool = new ElevenLabsSpeechTool(Keys(), handler: stub.Handler);
        var none = await tool.ExecuteAsync(Args(new { text = "  " }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.Equal("Error: text is required (or voices: true to list voices).", none.Output);
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        try
        {
            var tooLong = await tool.ExecuteAsync(Args(new { text = new string('a', 5_001), model = "eleven_v3" }), ContextFor(_root.Path, PermissionPreset.FullAccess),
                CancellationToken.None);
            Assert.Equal("Error: eleven_v3 takes at most 5,000 characters per request; this text has 5,001. Split it into parts and save each one.", tooLong.Output);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task AFailureFromElevenLabsIsTheAnswer()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/text-to-speech/6WwXjDDEMyNmFG95zycZ"] = [Answer.Json(402, """{"detail":{"message":"quota_exceeded"}}""")],
        });
        var result = await new ElevenLabsSpeechTool(Keys(), handler: stub.Handler)
            .ExecuteAsync(Args(new { text = "Hello" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.Equal("Error: ElevenLabs says the account is out of credits or needs a paid plan (quota_exceeded).", result.Output);
        Assert.False(Directory.Exists(_root["generated"]));
    }

    [Fact]
    public async Task ARewoundTurnTakesTheFileAway()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/text-to-speech/6WwXjDDEMyNmFG95zycZ"] = [Answer.Bytes([9], "audio/mpeg")],
        });
        using var store = new TempDirectory("vision-speech-checkpoints");
        var recorder = new TurnRecorder(new CheckpointStore(store.Path), "chat", "turn", _root.Path, "say hi");
        var context = ContextFor(_root.Path, PermissionPreset.FullAccess) with { Checkpoint = recorder };
        await new ElevenLabsSpeechTool(Keys(), handler: stub.Handler).ExecuteAsync(Args(new { text = "Hi" }), context, CancellationToken.None);
        Assert.Equal(1, recorder.Count); // kept as "didn't exist" before the write
        var file = _root["generated/audio/hi.mp3"];
        Assert.True(File.Exists(file));

        // Rewinding the turn deletes the file it made.
        var turn = recorder.Finish();
        Assert.NotNull(turn);
        var checkpoints = new CheckpointStore(store.Path);
        CheckpointRewind.Apply(checkpoints, CheckpointRewind.Plan(checkpoints, turn), includeConflicts: false);
        Assert.False(File.Exists(file));
    }
}
