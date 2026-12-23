namespace Vision.Core.Tests;

/// <summary>The builtin skills for writing Godot 4 gameplay code that moves the way the camera
/// looks (godot-4-gameplay) and for making a game feel good to play (game-feel). Ported from the
/// godot-4-gameplay and game-feel cases of WorkshopSkillsTests.swift, plus the Windows wording.</summary>
public sealed class GameplaySkillsTests : IDisposable
{
    private readonly TempDirectory _temp = new("vision-gameplay-skills");

    public void Dispose() => _temp.Dispose();

    /// <summary>Home and app-support both at the temp root, so the builtin folder is
    /// &lt;temp&gt;/skills-builtin exactly as SkillLocations places it.</summary>
    private SkillLocations Locations => new(_temp.Path, _temp.Path);

    private string Builtin => Locations.BuiltinSkills;

    private string Installed()
    {
        BuiltinSkills.Install(Builtin);
        return Builtin;
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine([Builtin, .. relative.Split('/')]));

    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    /// <summary>The Godot 3 habits the skills exist to stamp out.</summary>
    private static readonly string[] Godot3 =
        ["yield(", "KinematicBody", "move_and_slide(velocity", "setget", "deg2rad", "rand_range(", ".instance()", "connect(\""];

    private static readonly string[] GodotFiles =
    [
        "third_person.gd", "first_person.gd", "topdown2d.gd", "platformer2d.gd", "input_setup.gd",
        "movement_check.gd", "godot3-to-4.md", "art-and-style.md",
        "platformer2d_feel.gd", "follow_camera_3d.gd", "screen_shake_2d.gd", "save_game.gd",
        "framerate_check.gd", "godot-habits.md",
    ];

    [Fact]
    public void BothSkillsInstallParseAndAreFound()
    {
        Installed();
        foreach (var slug in new[] { "godot-4-gameplay", "game-feel" })
        {
            var doc = SkillDocument.Parse(Read($"{slug}/SKILL.md"));
            Assert.Equal(slug, doc["name"]);
            var description = doc["description"] ?? "";
            Assert.False(string.IsNullOrEmpty(description), slug);
            // The skill catalog shows 300 characters of the description.
            Assert.True(description.Length <= 300, $"{slug}'s description is {description.Length} characters");
            Assert.DoesNotContain("\n", description);
        }
        var found = SkillCatalog.LoadAll(null, Locations, SkillSources.None);
        var godot = Assert.Single(found, s => s.Name == "godot-4-gameplay");
        Assert.Equal(SkillOrigin.Builtin, godot.Origin);
        Assert.True(godot.UserInvocable);
        Assert.True(godot.ModelInvocable);
        var files = godot.Resources();
        foreach (var name in GodotFiles) Assert.Contains(name, files);
        Assert.Equal(GodotFiles.Order(StringComparer.Ordinal), files);
    }

    [Fact]
    public void TheGodotFilesAreGodot4AndCameraRelative()
    {
        Installed();
        var scripts = new[]
        {
            "third_person.gd", "first_person.gd", "topdown2d.gd", "platformer2d.gd", "input_setup.gd", "movement_check.gd",
            "platformer2d_feel.gd", "follow_camera_3d.gd", "screen_shake_2d.gd", "save_game.gd", "framerate_check.gd",
        };
        foreach (var name in scripts)
        {
            var code = Read($"godot-4-gameplay/{name}");
            foreach (var bad in Godot3.Append("Spatial")) Assert.False(code.Contains(bad), $"{name} contains Godot 3 code: {bad}");
            foreach (var line in code.Split('\n'))
            {
                var t = line.Trim(' ', '\t');
                // Godot 4 spells these as annotations: @onready, @export, @tool.
                Assert.False(t.StartsWith("onready ") || t.StartsWith("export ") || t.StartsWith("export(") || t == "tool",
                    $"{name}: Godot 3 keyword in “{t}”");
            }
            Assert.False(code.Contains("    \t") || code.Contains("\t    "), $"{name} mixes tabs and spaces (a GDScript parse error)");
            Assert.DoesNotContain("\r", code);
        }
        var third = Read("godot-4-gameplay/third_person.gd");
        // Movement is rotated by the camera's yaw, not the body's basis.
        Assert.Contains("Basis(Vector3.UP, pivot.global_rotation.y) * Vector3(input.x, 0.0, input.y)", third);
        Assert.Contains("move_and_slide()", third);
        Assert.Contains("clampf(pivot.rotation.x", third);
        // 2D up is -Y: get_vector's third argument is up.
        Assert.Contains("\"move_up\", \"move_down\"", Read("godot-4-gameplay/topdown2d.gd"));
        // A 2D jump is a negative y velocity.
        Assert.Contains("JUMP_VELOCITY := -", Read("godot-4-gameplay/platformer2d.gd"));

        var check = Read("godot-4-gameplay/movement_check.gd");
        Assert.StartsWith("extends SceneTree", check);
        Assert.Contains("OS.get_cmdline_user_args()", check);
        Assert.Contains("print(\"RESULT \" + JSON.stringify(", check);
        Assert.Contains("const YAWS := [0.0, 90.0, 180.0, -45.0]", check);

        var skill = Read("godot-4-gameplay/SKILL.md");
        Assert.Contains("--check-only --script", skill);
        Assert.Contains("movement_check.gd -- res://player.tscn", skill);
        Assert.Contains("Vector3.MODEL_FRONT", skill);
    }

    [Fact]
    public void TheGodotHabitsAndTheFrameRateCheck()
    {
        Installed();
        var skill = Read("godot-4-gameplay/SKILL.md");
        // SKILL.md stays short; detail goes in godot-habits.md.
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(skill) < 9_216, "godot-4-gameplay's SKILL.md grew past 9 KB");
        foreach (var needle in new[]
                 {
                     "# Habits that make Godot code right", "godot-habits.md", "1.0 - exp(-k * delta)",
                     "add_excluded_object(get_rid())", "1 << (N - 1)", "set_collision_mask_value(3, true)",
                     "FileAccess.store_var", "framerate_check.gd -- res://player.tscn",
                 })
        {
            Assert.Contains(needle, skill);
        }

        // Each habit is wrong code, right code and why.
        var habits = Read("godot-4-gameplay/godot-habits.md");
        Assert.True(Count(habits, "\n### ") >= 20, "at least 20 habits");
        Assert.True(Count(habits, "Wrong:") >= 15, "at least 15 wrong examples");
        Assert.True(Count(habits, "Why:") >= 20, "a why for every habit");
        foreach (var needle in new[]
                 {
                     "1.0 - exp(-smoothing * delta)", "move_toward(velocity.x, axis * MAX_SPEED, rate * delta)",
                     "COYOTE_TIME", "JUMP_BUFFER_TIME", "add_excluded_object(get_rid())", "floor_snap_length",
                     "one_way_collision", "set_collision_mask_value", "health_changed.emit(health)",
                     "duplicate()", "store_var", "JSON.parse_string", "enum State", "cooldown.is_stopped()",
                     "Dictionary[String, int]",
                 })
        {
            Assert.Contains(needle, habits);
        }
        foreach (var bad in Godot3) Assert.False(habits.Contains(bad), $"godot-habits.md contains Godot 3 code: {bad}");

        // The starting points never smooth with a constant weight.
        foreach (var name in new[] { "third_person.gd", "follow_camera_3d.gd", "platformer2d_feel.gd", "screen_shake_2d.gd" })
        {
            foreach (var line in Read($"godot-4-gameplay/{name}").Split('\n').Where(l => l.Contains("lerp")))
            {
                var t = line.Trim(' ', '\t');
                if (t.StartsWith('#')) continue;
                Assert.True(t.Contains("exp(-"), $"{name}: frame-rate dependent lerp in “{t}”");
            }
        }
        Assert.Contains("spring_arm.add_excluded_object(get_rid())", Read("godot-4-gameplay/third_person.gd"));
        var feel = Read("godot-4-gameplay/platformer2d_feel.gd");
        foreach (var needle in new[]
                 {
                     "coyote_time", "jump_buffer_time", "Input.is_action_just_released(\"jump\")", "fall_gravity_scale",
                     "move_toward(velocity.x, axis * max_speed, rate * delta)", "## Scene:",
                 })
        {
            Assert.Contains(needle, feel);
        }
        var camera = Read("godot-4-gameplay/follow_camera_3d.gd");
        Assert.Contains("1.0 - exp(-smoothing * delta)", camera);
        Assert.Contains("## Scene:", camera);
        var shake = Read("godot-4-gameplay/screen_shake_2d.gd");
        Assert.Contains("trauma * trauma", shake);
        Assert.Contains("offset = _rest_offset", shake); // the shake ends exactly at rest
        Assert.Contains("## Scene:", shake);
        var save = Read("godot-4-gameplay/save_game.gd");
        Assert.Contains("file.store_var(", save);
        Assert.Contains("file.get_var()", save);
        Assert.Contains("ConfigFile", save);
        Assert.Contains("## Scene:", save);

        var check = Read("godot-4-gameplay/framerate_check.gd");
        Assert.StartsWith("extends SceneTree", check);
        Assert.Contains("OS.get_cmdline_user_args()", check);
        Assert.Contains("print(\"RESULT \" + JSON.stringify(", check);
        Assert.Contains("const RATES := [30, 60, 144]", check);
        Assert.Contains("Engine.physics_ticks_per_second = rate", check);
        Assert.Contains("const TOLERANCE := 0.05", check);
    }

    [Fact]
    public void TheGameFeelSkillInstallsParsesAndCarriesTheCatalog()
    {
        Installed();
        var text = Read("game-feel/SKILL.md");
        var doc = SkillDocument.Parse(text);
        Assert.Equal("game-feel", doc["name"]);
        var description = doc["description"];
        Assert.NotNull(description);
        Assert.True(description.Length <= 300, "the skill catalog shows 300 characters of the description");
        foreach (var word in new[] { "controls", "camera", "coyote time", "screen shake", "Godot 4" }) Assert.Contains(word, description);
        var found = SkillCatalog.LoadAll(null, Locations, SkillSources.None);
        var skill = Assert.Single(found, s => s.Name == "game-feel");
        Assert.Equal(SkillOrigin.Builtin, skill.Origin);
        Assert.True(skill.ModelInvocable);
        Assert.Contains("reference.md", skill.Resources());

        // The skill: the numbers, Godot 4 code, the checks Godot can make, and what needs a playtest.
        foreach (var needle in new[]
                 {
                     "# The numbers that matter", "# Godot 4 patterns", "# Review my game", "reference.md",
                     "godot-4-gameplay", "movement_check.gd", "--check-only --script", "Needs a playtest",
                     "python -m periscope.packs godot run TASK FILE.gd", "python -m periscope.packs seed-game-feel",
                     "1 - exp(-k * delta)", "coyote_time_2d", "jump_buffer_2d", "screen_shake", "springarm_no_clip",
                     "create_timer(duration, true, false, true)",
                 })
        {
            Assert.Contains(needle, text);
        }
        Assert.True(Count(text, "```gdscript") >= 3, "at least three Godot 4 code blocks");
        Assert.Contains("extends CharacterBody2D", text);
        Assert.Contains("move_and_slide()", text);

        // reference.md is Periscope's game-feel catalog, rendered: about a hundred notes in nine topics.
        var reference = Read("game-feel/reference.md");
        Assert.StartsWith("# Game feel and the 3Cs: reference", reference);
        Assert.Contains("Generated from Periscope's game-feel catalog", reference);
        foreach (var topic in new[]
                 {
                     "## Character", "## Camera", "## Controls", "## Feedback and juice", "## Readability",
                     "## Physics setup", "## Performance feel", "## Level and difficulty", "## Accessibility",
                 })
        {
            Assert.Contains($"\n{topic}\n", reference);
        }
        Assert.True(reference.Split('\n').Count(l => l.StartsWith("- **")) >= 100, "about a hundred notes");
        foreach (var needle in new[]
                 {
                     "**Coyote time**", "**Jump buffering**", "**Hit-stop**", "**Trauma-based screen shake**",
                     "Godot task `coyote_time_2d`", "**Limit flashing**",
                 })
        {
            Assert.Contains(needle, reference);
        }
        // Godot 4 throughout: none of the Godot 3 spellings the skills exist to stamp out.
        foreach (var bad in Godot3.Append("Spatial"))
        {
            Assert.False(text.Contains(bad), $"SKILL.md: {bad}");
            Assert.False(reference.Contains(bad), $"reference.md: {bad}");
        }
    }

    [Fact]
    public void TheGameFeelReviewPrintsTheChecklistWithTheCliOrTheRoute()
    {
        Installed();
        var text = Read("game-feel/SKILL.md");
        Assert.Contains("python -m periscope.packs game-feel checklist --topic camera", text);
        Assert.Contains("`/packs/game-feel/checklist?topic=camera&format=text` with the `periscope`", text);
        Assert.Contains("leave the topic out for all of it", text);
    }

    [Fact]
    public void OnWindowsTheChecksRunTheConsoleBuildOfGodot()
    {
        Installed();
        // The plain Godot .exe is a GUI program: a parse error or a FAIL line would never reach the model.
        var godot = Read("godot-4-gameplay/SKILL.md");
        Assert.Contains("Godot_v4.x-stable_win64_console.exe", godot);
        Assert.Contains("the plain `.exe` prints nothing", godot);
        // In PowerShell the <godot> of the commands is a quoted path run with the call operator.
        Assert.Contains("`<godot>` above becomes", godot);
        Assert.Contains(@"`& 'C:\Tools\Godot\Godot_v4.4-stable_win64_console.exe' --headless ...`", godot);
        Assert.Contains("follow the `godot-debugging` skill", godot);
        var feel = Read("game-feel/SKILL.md");
        Assert.Contains("`<godot>` is the `_console.exe`", feel);
        foreach (var text in new[] { godot, feel })
        {
            Assert.DoesNotContain("/Applications", text);
            Assert.DoesNotContain("Godot.app", text);
            Assert.DoesNotContain("macOS", text);
        }

        // godot-debugging hands movement, camera and look work to the gameplay skill.
        var debugging = SkillDocument.Parse(Read("godot-debugging/SKILL.md"));
        Assert.Contains("Use the\n`godot-4-gameplay` skill: verified Godot 4 patterns", debugging.Body);
    }

    [Fact]
    public void TheShippedTextMatchesWhatTheInstallWrote()
    {
        // An identical copy is left alone, so a second launch reports nothing for either skill.
        Assert.Contains("godot-4-gameplay", BuiltinSkills.Install(Builtin));
        Assert.DoesNotContain("godot-4-gameplay", BuiltinSkills.Install(Builtin));
        Assert.Equal(BuiltinSkills.GodotGameplay.SkillMarkdown, Read("godot-4-gameplay/SKILL.md"));
        Assert.Equal(BuiltinSkills.GameFeel.SkillMarkdown, Read("game-feel/SKILL.md"));
        foreach (var (name, text) in BuiltinSkills.GodotGameplay.Files) Assert.Equal(text, Read($"godot-4-gameplay/{name}"));
        foreach (var (name, text) in BuiltinSkills.GameFeel.Files) Assert.Equal(text, Read($"game-feel/{name}"));

        // A stale bundled script is repaired and reported on the next launch.
        File.WriteAllText(Path.Combine(Builtin, "godot-4-gameplay", "movement_check.gd"), "extends Node\n");
        Assert.Equal(["godot-4-gameplay"], BuiltinSkills.Install(Builtin));
        Assert.Equal(BuiltinSkills.GodotGameplay.Files["movement_check.gd"], Read("godot-4-gameplay/movement_check.gd"));
    }
}
