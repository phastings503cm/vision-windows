namespace Vision.Core;

// MARK: - Builtin skill: game-feel
//
// Ported from the Mac's BuiltinSkillsWorkshop.swift. Every code block in its SKILL.md parses on
// Godot 4.8 and the platformer core passes Periscope's platformer2d task. reference.md is exactly
// Periscope's game_feel.render_markdown() (edit the catalog in periscope/packs/game_feel.py and
// regenerate it, not here), and Periscope's tests parse-check every snippet in it on Godot 4.8.
// The text is the Mac's, except where Windows runs Godot differently (the _console.exe build).
// The GDScript is tab-indented, as Godot writes it: keep the tabs.

public static partial class BuiltinSkills
{
    // MARK: - game-feel

    public static BuiltinSkill GameFeel { get; } = new("game-feel",
        """
        ---
        name: game-feel
        description: >-
          Use when making a game's controls, camera or feedback feel good: tuning a
          platformer or shooter (acceleration, jumps, coyote time, camera smoothing,
          screen shake, hit-stop), or reviewing how a Godot 4 game feels. The numbers
          that matter, Godot 4 code, and a review procedure.
        ---

        # Goal

        A game that feels responsive, fair and readable, built from the "3Cs"
        (**character**, **camera**, **controls**) plus **juice** (the feedback that
        makes actions land). Give the user concrete numbers, the reason for each, and
        Godot 4 code, then prove what Godot can prove and say plainly what needs a
        playtest.

        `read_file` the bundled `reference.md` for the full catalog (about 100 notes by
        topic, each with its number, why and a Godot 4 way to do it, most with a snippet
        that parses on Godot 4.8). Use the `godot-4-gameplay` skill alongside this one
        for directions, input setup and Godot 3 to 4 renames.

        # The numbers that matter

        Starting values, not laws: tune them by playing. "Godot task" means Periscope's
        Godot suite has a task that proves the pattern on Godot 4 (with its own numbers
        and scene).

        | What | Starting value | Why |
        |---|---|---|
        | Time to top speed | 0.05-0.25 s | slower reads as lag, instant as stiff |
        | Deceleration | 1.5-3x acceleration | sliding to a stop feels like ice |
        | Air control | 50-80% of ground acceleration | keeps the arc, still correctable |
        | Coyote time | 0.08-0.15 s (0.1), closed on jump | players jump a few frames late (Godot task `coyote_time_2d`) |
        | Jump buffer | about 0.1 s, fresh press only | players press a few frames early (`jump_buffer_2d`) |
        | Variable jump | halve upward speed on release | tap = short hop (`variable_jump_2d`) |
        | Fall gravity | 1.5-3x while falling | less floaty (`variable_jump_2d`) |
        | Jump from design | gravity = 2h/t², speed = 2h/t, t 0.3-0.5 s | tune height and hang time directly |
        | Camera smoothing | weight `1 - exp(-k * delta)`, k 4-10 | same at any frame rate (`camera_follow_smooth`) |
        | Camera deadzone / look-ahead | 10-30% / 10-25% of the screen | no jiggle; see what's coming |
        | Screen shake | trauma² on the offset, decay per second | fades smoothly, any fps (`screen_shake`) |
        | Third-person camera | never inside walls (SpringArm3D) | walls hide the action (`springarm_no_clip`) |
        | 2D camera limits | from the level's used rect × tile size | never show the void (`camera2d_limits`) |
        | Field of view | 3rd person 60-75° vertical; 1st person 70-80° vertical + slider | Godot's `fov` is vertical by default |
        | Pitch clamp | about ±89° | the view never flips (`mouselook_clamp`) |
        | Hit-stop | 2-6 frames | impacts feel heavy |
        | Hit flash / i-frames | 2-6 frames / 0.5-1.5 s | hits are clear; no cascades |
        | Enemy telegraph | 0.3-1 s wind-up | dodging is skill, not luck |
        | Stick deadzone | 0.1-0.25, radial (`Input.get_vector`) | smooth diagonals |
        | Retry after death | under 1 s (precision games) | waiting turns failure into frustration |
        | Flashing | at most 3 full-screen flashes per second | photosensitive players |

        Frame-rate independence underlies most of these: scale every per-second change
        by delta, count timers in game seconds (`framerate_independent_2d`,
        `cooldown_timer`), and never multiply mouse motion by delta (it is already a
        distance; stick look is a rate and needs delta).

        # Godot 4 patterns

        A platformer core with the feel pieces wired together (side view, 2D, up is -Y).
        It parses on Godot 4.8 and passes every check of Periscope's `platformer2d`
        task (falls and lands, stands still, jumps, no jump in mid-air, runs both ways):

        ```gdscript
        extends CharacterBody2D
        ## Platformer feel core: acceleration and friction, air control, coyote time, jump buffer,
        ## variable jump height, heavier fall, fall cap. Every change is scaled by delta.

        const MAX_SPEED := 220.0
        const ACCELERATION := 1800.0       # full speed in about 0.12 s
        const FRICTION := 3000.0           # stops faster than it starts
        const AIR_CONTROL := 0.65
        const JUMP_HEIGHT := 96.0
        const TIME_TO_APEX := 0.38
        const FALL_MULTIPLIER := 2.0
        const MAX_FALL_SPEED := 900.0
        const COYOTE_TIME := 0.1
        const JUMP_BUFFER := 0.1

        var jump_velocity := -2.0 * JUMP_HEIGHT / TIME_TO_APEX
        var jump_gravity := 2.0 * JUMP_HEIGHT / (TIME_TO_APEX * TIME_TO_APEX)
        var coyote_left := 0.0
        var buffer_left := 0.0


        func _physics_process(delta: float) -> void:
        	coyote_left = COYOTE_TIME if is_on_floor() else coyote_left - delta
        	buffer_left -= delta
        	if Input.is_action_just_pressed("jump"):
        		buffer_left = JUMP_BUFFER
        	if not is_on_floor():
        		var g := jump_gravity * (FALL_MULTIPLIER if velocity.y > 0.0 else 1.0)
        		velocity.y = minf(velocity.y + g * delta, MAX_FALL_SPEED)
        	if buffer_left > 0.0 and coyote_left > 0.0:
        		velocity.y = jump_velocity
        		buffer_left = 0.0
        		coyote_left = 0.0
        	if Input.is_action_just_released("jump") and velocity.y < 0.0:
        		velocity.y *= 0.5
        	var input_x := Input.get_axis("move_left", "move_right")
        	var accel := ACCELERATION if is_on_floor() else ACCELERATION * AIR_CONTROL
        	if input_x == 0.0:
        		velocity.x = move_toward(velocity.x, 0.0, FRICTION * delta)
        	else:
        		velocity.x = move_toward(velocity.x, input_x * MAX_SPEED, accel * delta)
        	move_and_slide()
        ```

        Trauma screen shake on a Camera2D (the HUD lives on a CanvasLayer, so it never
        shakes), with the accessibility setting built in:

        ```gdscript
        extends Camera2D
        ## Shake strength is trauma squared; trauma decays per second; only the offset moves.

        const MAX_OFFSET := Vector2(24, 18)
        const DECAY := 1.5

        var trauma := 0.0
        var shake_setting := 1.0           # 0..1 from the options menu


        func add_trauma(amount: float) -> void:
        	trauma = minf(trauma + amount * shake_setting, 1.0)


        func _process(delta: float) -> void:
        	trauma = maxf(trauma - DECAY * delta, 0.0)
        	var strength := trauma * trauma
        	offset = MAX_OFFSET * strength * Vector2(randf_range(-1.0, 1.0), randf_range(-1.0, 1.0))
        ```

        Hit-stop that works even though the time scale is 0 (the timer ignores it):

        ```gdscript
        extends Node


        func hit_stop(duration: float = 0.06) -> void:
        	Engine.time_scale = 0.0
        	await get_tree().create_timer(duration, true, false, true).timeout
        	Engine.time_scale = 1.0
        ```

        # Prove it with Godot, and say what needs a playtest

        1. **Parse check** every script you write (`<godot>` is the `_console.exe`
           build on Windows; the plain `.exe` prints nothing):
           `<godot> --headless --path <project> --check-only --script res://player.gd`
        2. **Directions**: run the `godot-4-gameplay` skill's `movement_check.gd` on the
           player (WASD from the camera's point of view, 2D up is -Y, jump and land).
        3. **Feel patterns**: Periscope's Godot suite has tasks that measure them on a
           real Godot: `coyote_time_2d`, `jump_buffer_2d`, `variable_jump_2d`,
           `framerate_independent_2d`, `camera_follow_smooth`, `screen_shake`,
           `springarm_no_clip`, `camera2d_limits`, `slope_3d`, `collision_layers`,
           `one_way_platform_2d`, `cooldown_timer`, `state_machine_enemy`,
           `move3d_camera_relative`, `move2d_topdown`, `mouselook_clamp`,
           `face_movement_3d`. List them with `python -m periscope.packs godot tasks`
           and run one with `python -m periscope.packs godot run TASK FILE.gd`. Each
           task's prompt fixes its own numbers and scene, so it checks a script written
           for that prompt: use it to prove a pattern works on Godot 4 (and to check a
           model's answer), not to grade the user's own script, whose numbers differ.
        4. **Needs a playtest** (Godot can't judge these, so never claim them as
           verified): how heavy or snappy the movement feels, air control and apex hang,
           camera comfort (deadzone, look-ahead, FOV, motion sickness), how much shake,
           hit-stop and squash is right, whether telegraphs and silhouettes read,
           difficulty and pacing, input latency on the user's hardware, and smoothness
           at their refresh rate. Tell the user what to try and what to look for. A
           debug Label that prints velocity and the timers, or counting frames in a
           60 fps screen recording, turns "feels late" into a number.

        # Review my game

        1. Ask what the game is (genre, 2D or 3D, keyboard or gamepad) and the feel the
           user wants (tight and precise, or weighty and deliberate).
        2. Read the player, camera and input code. Write down every feel number you find
           (speeds, accelerations, gravity, timers, smoothing, shake) and note where code
           uses frames, fixed lerp weights or Godot 3 APIs.
        3. Go through the checklist topic by topic, the 3Cs first, then juice,
           readability, physics, performance, levels and accessibility. Periscope prints
           it (`python -m periscope.packs game-feel checklist --topic camera`, or GET
           `/packs/game-feel/checklist?topic=camera&format=text` with the `periscope`
           tool; leave the topic out for all of it); `reference.md` has the same items
           with the numbers. An item marked `[Godot: task]` names the suite task that proves the
           pattern; that task won't grade this game's script (its numbers and scene
           differ), so compare the code with the pattern instead. Mark each item pass,
           fail, or needs a playtest, with the number found and the target.
        4. Give the 3-5 changes that will improve the feel most, each with the Godot 4
           code, smallest first. Parse-check them, and run the matching suite task on a
           script written to its prompt when the user wants proof the pattern works.
        5. End with the playtest list from step 4 of the previous section, tailored to
           this game.

        If the user keeps the "Game feel & 3Cs" knowledge pack (Periscope seeds it with
        `python -m periscope.packs seed-game-feel`), its confirmed notes also reach
        their local models through retrieval; the notes Godot checked are confirmed
        already, and the rest wait for the user's review.
        """)
    {
        Files = new Dictionary<string, string>
        {
            ["reference.md"] = """
                # Game feel and the 3Cs: reference

                104 notes on how a game feels to play, each with the number that matters, why it matters, and how to do it in Godot 4. Generated from Periscope's game-feel catalog (`periscope/packs/game_feel.py`); edit the catalog, not this file.

                Confidence: **measured**: follows from the maths, or a Godot task measures it; **convention**: what designers widely do; the numbers are the usual choices, not laws; **rule-of-thumb**: a starting value to tune by playing.

                24 notes name a Godot suite task that proves the pattern on Godot 4. `python -m periscope.packs godot run TASK FILE.gd` grades a script written to that task's prompt; the task fixes its own numbers, scene and names, so it won't grade a game's own script. 86 notes have a snippet; snippets assume the declarations shown with them.

                Topics: [Character](#character), [Camera](#camera), [Controls](#controls), [Feedback and juice](#feedback-and-juice), [Readability](#readability), [Physics setup](#physics-setup), [Performance feel](#performance-feel), [Level and difficulty](#level-and-difficulty), [Accessibility](#accessibility).

                ## Character

                How the player's avatar moves: acceleration, jumps, and the forgiveness that makes them feel fair.

                - **Time to top speed** (rule-of-thumb). A responsive action or platformer character reaches full speed in roughly 0.05-0.25 s (3-15 frames at 60 fps), because players read a longer ramp as lag and an instant start as stiff and twitchy.
                  Godot 4: Accelerate with `move_toward` scaled by delta and pick ACCELERATION = MAX_SPEED / time_to_top_speed.
                  Assumes: `const MAX_SPEED := 300.0`; `const ACCELERATION := 1500.0`; `var input_x := 0.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  velocity.x = move_toward(velocity.x, input_x * MAX_SPEED, ACCELERATION * delta)
                  ```
                - **Deceleration** (rule-of-thumb). Let the character stop faster than it starts (deceleration about 1.5-3x the acceleration, stopping in 0.03-0.15 s), because a long slide after the key is released makes small platforms feel like ice.
                  Godot 4: Use a separate FRICTION constant when there is no input and move the speed toward zero with it.
                  Assumes: `const FRICTION := 3000.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  velocity.x = move_toward(velocity.x, 0.0, FRICTION * delta)
                  ```
                - **Turning around** (rule-of-thumb). When the input points against the current velocity, use a stronger turn-around deceleration (about 2-4x the normal acceleration, or an instant flip), so reversing direction feels snappy instead of skidding.
                  Godot 4: Pick the rate by comparing the input with the velocity before calling `move_toward`.
                  Assumes: `const ACCELERATION := 1500.0`; `const TURN_ACCELERATION := 4500.0`; `var input_x := 0.0`
                  ```gdscript
                  var rate := TURN_ACCELERATION if input_x * velocity.x < 0.0 else ACCELERATION
                  ```
                - **Air control** (rule-of-thumb). Give the character less horizontal acceleration in the air than on the ground (commonly 50-80% of it), so jumps keep their arc and commitment but can still be corrected mid-air.
                  Godot 4: Choose the acceleration from `is_on_floor()` each physics frame.
                  Assumes: `const ACCELERATION := 1500.0`; `const AIR_CONTROL := 0.65`
                  ```gdscript
                  var accel := ACCELERATION if is_on_floor() else ACCELERATION * AIR_CONTROL
                  ```
                - **Coyote time** (convention; Godot task `coyote_time_2d`). Coyote time lets the player still jump for about 0.08-0.15 s (5-9 frames at 60 fps; 0.1 s is typical) after running off a ledge, because players press jump from what they see, a few frames after the edge has passed.
                  Godot 4: Keep a timer that refills to COYOTE_TIME while `is_on_floor()` and counts down by delta in the air, and allow the jump while it is above zero.
                  Assumes: `const COYOTE_TIME := 0.1`; `var coyote_left := 0.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  if is_on_floor(): coyote_left = COYOTE_TIME
                  else: coyote_left -= delta
                  ```
                - **Coyote time is one jump** (measured; Godot task `coyote_time_2d`). Close the coyote window the moment the player jumps (set the timer to 0), otherwise a second press inside the same 0.1 s gives a free double jump.
                  Godot 4: Zero the timer in the same branch that sets the jump velocity.
                  Assumes: `const JUMP_VELOCITY := -400.0`; `var coyote_left := 0.0`
                  ```gdscript
                  if Input.is_action_just_pressed("jump") and coyote_left > 0.0:
                  	velocity.y = JUMP_VELOCITY
                  	coyote_left = 0.0
                  ```
                - **Jump buffering** (convention; Godot task `jump_buffer_2d`). Jump buffering remembers a jump press for about 0.1 s (0.08-0.15 s) and jumps on landing, because players often press a few frames before touching the ground and a dropped press feels like the game ignored them.
                  Godot 4: Set a buffer timer on `Input.is_action_just_pressed("jump")`, count it down by delta, and jump when `is_on_floor()` while it is above zero.
                  Assumes: `const JUMP_BUFFER := 0.1`; `const JUMP_VELOCITY := -400.0`; `var buffer_left := 0.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  if Input.is_action_just_pressed("jump"): buffer_left = JUMP_BUFFER
                  buffer_left -= delta
                  if is_on_floor() and buffer_left > 0.0: velocity.y = JUMP_VELOCITY
                  ```
                - **A buffered jump needs a fresh press** (measured; Godot task `jump_buffer_2d`). Fill the jump buffer only from a new press and let it expire after its 0.1 s or so, so holding the button doesn't bunny-hop on every landing and a press from long before the landing doesn't fire a jump the player no longer wants.
                  Godot 4: Fill it on `Input.is_action_just_pressed` (not `Input.is_action_pressed`) and clear it when the jump happens or the time runs out.
                - **Variable jump height** (convention; Godot task `variable_jump_2d`). Releasing jump while still rising should cut the upward speed (halving it is common), so a quick tap gives a clearly lower hop than a held jump (under 70% of its height) and players pick the jump size by feel.
                  Godot 4: Halve the upward velocity on release while it is still negative (rising in 2D).
                  ```gdscript
                  if Input.is_action_just_released("jump") and velocity.y < 0.0:
                  	velocity.y *= 0.5
                  ```
                - **Faster fall** (convention; Godot task `variable_jump_2d`). Use about 1.5-3x gravity while falling, so the jump's arc is quick at the end instead of floaty, because players feel the descent more than the rise and a slow fall wastes their time.
                  Godot 4: Scale gravity by a FALL_MULTIPLIER when the vertical velocity points down (+y in 2D) before adding it.
                  Assumes: `const FALL_MULTIPLIER := 2.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  var g_scale := FALL_MULTIPLIER if velocity.y > 0.0 else 1.0
                  velocity += get_gravity() * g_scale * delta
                  ```
                - **Jump from height and time** (measured). Derive gravity and jump speed from the jump height h and the time to the apex t that you want (gravity = 2h/t², launch speed = 2h/t; t is often 0.3-0.5 s), so designers tune height and hang time directly instead of guessing two coupled numbers.
                  Godot 4: Compute both once from two design constants; the launch speed is negative because up is -y in 2D.
                  Assumes: `const JUMP_HEIGHT := 96.0`; `const TIME_TO_APEX := 0.4`
                  ```gdscript
                  var jump_gravity := 2.0 * JUMP_HEIGHT / (TIME_TO_APEX * TIME_TO_APEX)
                  var jump_velocity := -2.0 * JUMP_HEIGHT / TIME_TO_APEX
                  ```
                - **Apex hang** (rule-of-thumb). Briefly lower gravity near the top of a held jump (about 0.5x while the vertical speed is within roughly 10-20% of the launch speed), so the apex hangs for a moment and the player has time to aim the landing.
                  Godot 4: Scale gravity down while jump is held and the absolute vertical speed is under an APEX_BAND threshold.
                  Assumes: `const APEX_BAND := 60.0`
                  ```gdscript
                  var apex_scale := 0.5 if absf(velocity.y) < APEX_BAND and Input.is_action_pressed("jump") else 1.0
                  ```
                - **Terminal velocity** (rule-of-thumb). Cap the fall speed (often around 1-2x the jump's launch speed), so long falls stay readable and controllable and the character can't tunnel through thin floors at high speed.
                  Godot 4: Clamp the vertical speed after adding gravity (+y is down in 2D).
                  Assumes: `const MAX_FALL_SPEED := 700.0`
                  ```gdscript
                  velocity.y = minf(velocity.y, MAX_FALL_SPEED)
                  ```
                - **Corner correction** (rule-of-thumb). When a rising jump clips a ceiling corner by only a few pixels (about 2-8 px, or 10-25% of the character's width), nudge the character sideways and keep the jump, because a head-bonk on an edge the player barely touched feels unfair.
                  Godot 4: Probe the upward move with `test_move` and, if it hits, try it again shifted a few pixels sideways and move there when that one is free.
                  Assumes: `const NUDGE := 4.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  var up_move := Vector2(0, velocity.y * delta)
                  if velocity.y < 0.0 and test_move(global_transform, up_move) and not test_move(global_transform.translated(Vector2(NUDGE, 0)), up_move):
                  	position.x += NUDGE
                  ```
                - **Ledge forgiveness** (rule-of-thumb). When the character's feet arrive just below a platform's lip (within about 4-8 px, roughly a step's height), lift it onto the ledge instead of letting it slide down the wall, because missing by a sliver feels like the game cheated.
                  Godot 4: When moving into a wall while falling, `test_move` the body raised by STEP_HEIGHT and, if that move is free, shift `position.y` up by it.
                - **Instant response** (convention). Core actions should respond on the frame of the press or the next one (input-to-screen latency under about 100 ms feels immediate; each extra frame is felt in precise games), so jumps and dodges start without a wind-up.
                  Godot 4: Read the press in `_physics_process` and set the velocity before `move_and_slide()` in that same call; the animation follows the movement, not the other way round.
                  Assumes: `const JUMP_VELOCITY := -400.0`
                  ```gdscript
                  if Input.is_action_just_pressed("jump") and is_on_floor():
                  	velocity.y = JUMP_VELOCITY
                  move_and_slide()
                  ```
                - **Camera-relative movement** (measured; Godot task `move3d_camera_relative`). In a third-person or isometric 3D game, WASD must move relative to the camera (forward is where the camera looks, flattened onto the ground), because players steer by what they see and body- or world-relative movement turns inverted as soon as the camera rotates 90-180°.
                  Godot 4: Rotate the input vector by the camera pivot's yaw only.
                  Assumes: `var pivot: Node3D`; `var input := Vector2.ZERO`
                  ```gdscript
                  var dir := Basis(Vector3.UP, pivot.global_rotation.y) * Vector3(input.x, 0, input.y)
                  ```
                - **Diagonal speed** (measured; Godot task `move2d_topdown`). Normalise or clamp the movement input so diagonals aren't about 41% faster (√2 ≈ 1.41) than straight lines, which players notice and exploit.
                  Godot 4: `Input.get_vector("move_left", "move_right", "move_up", "move_down")` already limits the length to 1 and applies a round deadzone.
                  Assumes: `const SPEED := 200.0`
                  ```gdscript
                  velocity = Input.get_vector("move_left", "move_right", "move_up", "move_down") * SPEED
                  ```
                - **Facing the movement** (convention; Godot task `face_movement_3d`). Turn the character's visible model to face the direction it moves, finishing the turn within about 0.5 s, and keep that facing when it stops, so the player always reads where the character is heading.
                  Godot 4: Rotate the Model child, not the body, to the yaw `atan2(-dir.x, -dir.z)` (a model's front is -Z in Godot), and only while there is movement input, so it keeps its facing at rest.
                  Assumes: `var model: Node3D`; `var dir := Vector3.FORWARD`
                  ```gdscript
                  if dir.length_squared() > 0.01:
                  	model.rotation.y = atan2(-dir.x, -dir.z)
                  ```
                - **Smooth turning** (rule-of-thumb). Ease the model's turn over roughly 0.1-0.2 s instead of snapping, with a frame-rate-independent weight (1 - exp(-k * delta), k about 15-30 per second), because a snap reads as a glitch and a fixed weight per frame turns twice as fast at 120 fps as at 60 fps.
                  Godot 4: Use `lerp_angle`, which takes the short way round, with the weight `1.0 - exp(-TURN_SPEED * delta)`.
                  Assumes: `const TURN_SPEED := 20.0`; `var model: Node3D`; `var dir := Vector3.FORWARD`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  model.rotation.y = lerp_angle(model.rotation.y, atan2(-dir.x, -dir.z), 1.0 - exp(-TURN_SPEED * delta))
                  ```

                ## Camera

                Following, framing, smoothing and shake.

                - **Frame-rate-independent smoothing** (measured; Godot task `camera_follow_smooth`). Smooth a follow camera with the weight 1 - exp(-k * delta) (k about 4-10 per second), because a fixed lerp weight per frame such as 0.1 follows twice as fast at 120 fps as at 60 fps.
                  Godot 4: Lerp toward the goal with that weight each frame; Camera2D's own `position_smoothing_speed` uses speed × delta, close to it at normal speeds but not exact, and Camera3D has no smoothing of its own.
                  Assumes: `const SMOOTH_SPEED := 6.0`; `var goal := Vector3.ZERO`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  global_position = global_position.lerp(goal, 1.0 - exp(-SMOOTH_SPEED * delta))
                  ```
                - **Camera deadzone** (convention). Give a follow camera a deadzone (a central box, often 10-30% of the screen, where the player moves without the camera moving), so small corrections and idle animation don't jiggle the whole view.
                  Godot 4: Camera2D has one built in: enable `drag_horizontal_enabled` and `drag_vertical_enabled` and set the margins (0 is the centre, 1 the screen edge).
                  ```gdscript
                  drag_horizontal_enabled = true
                  drag_left_margin = 0.2
                  drag_right_margin = 0.2
                  ```
                - **Look-ahead** (rule-of-thumb). Lead the camera in the direction of movement (about 10-25% of the screen width), easing it over roughly 0.3-1 s when the direction changes, so the player sees more of what's coming than of what's behind.
                  Godot 4: Ease Camera2D's `offset.x` toward facing × LOOK_AHEAD with an exp-based weight.
                  Assumes: `const LOOK_AHEAD := 160.0`; `const LOOK_SPEED := 3.0`; `var facing := 1.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  offset.x = lerpf(offset.x, facing * LOOK_AHEAD, 1.0 - exp(-LOOK_SPEED * delta))
                  ```
                - **Vertical camera lag in platformers** (rule-of-thumb). In a side-view platformer, follow closely horizontally but move the camera vertically only when the player lands on a new height or leaves a tall band (vertical drag margins of about 0.3-0.5), so every jump doesn't bob the whole screen.
                  Godot 4: Update the camera's target height only while `is_on_floor()`, or use Camera2D's `drag_vertical_enabled` with large top and bottom margins.
                  Assumes: `var camera_target_y := 0.0`
                  ```gdscript
                  if is_on_floor(): camera_target_y = global_position.y
                  ```
                - **The camera never clips through walls** (convention; Godot task `springarm_no_clip`). A third-person camera must never end up inside or behind level geometry: pull it in toward the player at once when something blocks the view and ease it back out over about 0.2-1 s when clear, because a wall filling the screen hides exactly what the player needs to see.
                  Godot 4: Put the Camera3D under a `SpringArm3D` (`spring_length` = the full distance) and keep the player's own shapes out of its cast with `add_excluded_object(get_rid())` or its `collision_mask`.
                  Assumes: `var spring_arm: SpringArm3D`
                  ```gdscript
                  spring_arm.spring_length = 4.0
                  spring_arm.add_excluded_object(get_rid())
                  ```
                - **Camera limits** (measured; Godot task `camera2d_limits`). Clamp a 2D camera to the level's bounds, so it never shows the empty space outside the level, which breaks the illusion and gives away where the level ends.
                  Godot 4: Set Camera2D's `limit_left`, `limit_top`, `limit_right` and `limit_bottom` from the TileMapLayer's `get_used_rect()` times the tile size (the rect is in cells, the limits in pixels).
                  Assumes: `var ground: TileMapLayer`
                  ```gdscript
                  var used := ground.get_used_rect()
                  var cell := ground.tile_set.tile_size
                  limit_left = used.position.x * cell.x
                  ```
                - **Field of view** (rule-of-thumb). Third-person games commonly use about 60-75° of vertical field of view and first-person PC games about 70-80° vertical (about 102-112° horizontal at 16:9) with a slider, because a narrow view close to the camera makes some players motion-sick and a very wide one stretches the edges.
                  Godot 4: Camera3D's `fov` is vertical by default (`keep_aspect` is `Camera3D.KEEP_HEIGHT`); Godot's default of 75 is about 107° horizontal at 16:9.
                  ```gdscript
                  fov = 75.0
                  keep_aspect = Camera3D.KEEP_HEIGHT
                  ```
                - **Trauma-based screen shake** (convention; Godot task `screen_shake`). Drive screen shake from a trauma value (0 to 1) that hits add to and that decays over time, with shake strength = trauma² (or trauma³), so small hits barely shake, big ones shake hard, and every shake fades out smoothly.
                  Godot 4: Decay trauma by delta each frame and set Camera2D's `offset` from trauma squared times a random or noise value.
                  Assumes: `const DECAY := 0.8`; `const MAX_OFFSET := Vector2(32, 24)`; `var trauma := 0.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  trauma = maxf(trauma - DECAY * delta, 0.0)
                  offset = MAX_OFFSET * trauma * trauma * Vector2(randf_range(-1.0, 1.0), randf_range(-1.0, 1.0))
                  ```
                - **Shake decays per second** (measured; Godot task `screen_shake`). Decay screen shake per second, not per frame (for example trauma -= 0.8 * delta, so a full shake lasts 1.25 s and a light hit about 0.1-0.4 s), otherwise a shake lasts half as long at 120 fps as at 60 fps.
                  Godot 4: Subtract DECAY * delta from trauma in `_process(delta)` and clamp it at 0.
                - **Shake the offset, not the position** (measured; Godot task `screen_shake`). Shake the camera's offset (or a child pivot) and set it fresh every frame instead of adding to it, so the follow logic keeps owning the position and the view returns exactly to rest when the shake ends.
                  Godot 4: Camera2D: write `offset` every frame; 3D: shake a child node of the camera rig, never the node the follow code moves.
                - **Smooth, rotational shake** (rule-of-thumb). Prefer smooth noise sampled along time (about 10-30 Hz) over a fresh random value every frame, and in 3D prefer a small rotational shake (1-3°) over moving the camera, because per-frame jitter looks like a glitch at high refresh rates and moving a 3D camera can push it into walls.
                  Godot 4: Sample a `FastNoiseLite` with `get_noise_1d(time * SHAKE_FREQ)` for each axis and apply it to a child pivot's rotation.
                  Assumes: `const SHAKE_FREQ := 20.0`; `var noise := FastNoiseLite.new()`; `var time := 0.0`; `var strength := 0.0`
                  ```gdscript
                  rotation.z = deg_to_rad(2.0) * strength * noise.get_noise_1d(time * SHAKE_FREQ)
                  ```
                - **Never shake the UI** (convention). Keep the HUD and menus still while the world shakes or zooms, so health, ammo and text stay readable exactly when the action gets intense.
                  Godot 4: Put the HUD under a `CanvasLayer`; a Camera2D's offset, zoom and shake only move the world canvas.
                  ```gdscript
                  var hud := CanvasLayer.new()
                  hud.layer = 1
                  add_child(hud)
                  ```
                - **Room to react** (rule-of-thumb). Frame the view so hazards appear at least about 0.5-1 s of travel before the player reaches them at top speed, otherwise reacting turns into memorising the level.
                  Godot 4: Choose Camera2D's `zoom` (or the 3D camera distance) so half the visible width is at least MAX_SPEED × the reaction time in the direction of travel.
                - **Pitch clamp and no roll** (measured; Godot task `mouselook_clamp`). Clamp a first-person camera's pitch to about ±89°, and turn yaw and pitch on separate nodes, so the view can never flip over the top or roll the horizon.
                  Godot 4: Yaw the body or pivot with `rotate_y` and pitch a child head, clamping its `rotation.x` between `deg_to_rad(-89.0)` and `deg_to_rad(89.0)`.
                  Assumes: `const SENS := 0.002`; `var head: Node3D`; `var event := InputEventMouseMotion.new()`
                  ```gdscript
                  head.rotation.x = clampf(head.rotation.x - event.relative.y * SENS, deg_to_rad(-89.0), deg_to_rad(89.0))
                  ```
                - **Third-person pitch range** (rule-of-thumb). Clamp a third-person orbit camera's pitch tighter than first person, around ±70-80°, so it never swings over the character's head or under the floor, where the controls flip and the camera ends up inside the ground.
                  Godot 4: Clamp the camera pivot's `rotation.x` between `deg_to_rad(-75.0)` and `deg_to_rad(75.0)` (or narrower looking up from below).

                ## Controls

                Actions, remapping, sticks and input timing.

                - **Named actions** (convention). Gameplay code should read named Input Map actions (move_left, jump), never raw keycodes, so every device and every remapped binding works without changing code.
                  Godot 4: Define actions in Project Settings > Input Map and read them with `Input.is_action_just_pressed("jump")`.
                  ```gdscript
                  var jump_pressed := Input.is_action_just_pressed("jump")
                  ```
                - **Remapping** (convention). Let players rebind every action (keyboard, mouse and gamepad) and save the bindings, because fixed layouts lock out left-handed players, other keyboard layouts and players with disabilities.
                  Godot 4: Replace an action's events with `InputMap.action_erase_events` and `InputMap.action_add_event`, and save the events in a `ConfigFile` under user://.
                  Assumes: `var event: InputEvent = InputEventKey.new()`
                  ```gdscript
                  InputMap.action_erase_events("jump")
                  InputMap.action_add_event("jump", event)
                  ```
                - **Physical keys** (convention). Bind WASD-style movement by key position rather than by letter, so the layout lands in the same place on AZERTY, QWERTZ and Dvorak keyboards.
                  Godot 4: In the Input Map choose the physical keycode, or in code set `InputEventKey.physical_keycode` instead of `InputEventKey.keycode`.
                  ```gdscript
                  var ev := InputEventKey.new()
                  ev.physical_keycode = KEY_W
                  InputMap.action_add_event("move_forward", ev)
                  ```
                - **Radial stick deadzone** (convention). Use a radial (circular) deadzone of about 0.1-0.25 on analogue movement sticks and rescale the rest of the range, because per-axis deadzones snap diagonals onto the axes and make slow movement feel notchy.
                  Godot 4: `Input.get_vector` applies a circular deadzone and rescales (by default the average of its actions' deadzones; `InputMap.add_action` gives 0.2), while two `Input.get_axis` calls apply it per axis.
                  ```gdscript
                  var stick := Input.get_vector("move_left", "move_right", "move_up", "move_down", 0.2)
                  ```
                - **Stick look vs mouse look** (measured). Multiply analogue-stick look by delta (it is a turn rate, typically 120-300° per second at full tilt) but never multiply mouse motion by delta (it is already a distance), otherwise mouse sensitivity changes with the frame rate.
                  Godot 4: Mouse: `rotate_y(-event.relative.x * MOUSE_SENS)` in `_unhandled_input`; stick: `rotate_y(-look.x * STICK_SPEED * delta)` in `_physics_process`.
                  Assumes: `const MOUSE_SENS := 0.002`; `const STICK_SPEED := 3.0`; `var event := InputEventMouseMotion.new()`; `var look := Vector2.ZERO`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  rotate_y(-event.relative.x * MOUSE_SENS)
                  rotate_y(-look.x * STICK_SPEED * delta)
                  ```
                - **Buffering actions** (convention). Buffer action presses that arrive slightly early (about 0.1-0.2 s before the current move can be cancelled) and perform them as soon as allowed, so attack chains and dodges feel responsive instead of eating inputs.
                  Godot 4: Store the press with a time left (counted down by delta) and let the state machine consume it when the next action is allowed.
                  Assumes: `const ATTACK_BUFFER := 0.15`; `var attack_buffer := 0.0`
                  ```gdscript
                  if Input.is_action_just_pressed("attack"): attack_buffer = ATTACK_BUFFER
                  ```
                - **Timing windows with grace** (rule-of-thumb). Give combo and timing windows a little grace on both ends (about 2-6 frames, 0.03-0.1 s), because human timing varies by about that much and a one-frame window feels random.
                  Godot 4: Count windows in game seconds with delta or a Timer, never in frames, so they stay the same length at any frame rate.
                  Assumes: `var combo_window_left := 0.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  combo_window_left = maxf(combo_window_left - delta, 0.0)
                  ```
                - **UI first, then gameplay** (convention). Read gameplay input in `_unhandled_input` or by polling actions in `_physics_process`, so a UI control that handles a click or key first stops it from also firing a gameplay action.
                  Godot 4: Controls consume events before `_unhandled_input` runs; set a flag there and act on it in the physics step.
                  Assumes: `var want_jump := false`
                  ```gdscript
                  func _unhandled_input(event: InputEvent) -> void:
                  	if event.is_action_pressed("jump"):
                  		want_jump = true
                  ```
                - **Prompts for the device in use** (convention). Show button prompts for the device the player last used (keyboard and mouse, or gamepad) and switch at once, because wrong prompts make players guess.
                  Godot 4: In `_input`, set a flag from `event is InputEventJoypadButton` versus `InputEventKey` and mouse events (ignore stick motion inside the deadzone).
                  Assumes: `var using_gamepad := false`; `var event: InputEvent = InputEventKey.new()`
                  ```gdscript
                  using_gamepad = event is InputEventJoypadButton or event is InputEventJoypadMotion
                  ```
                - **Mouse capture** (convention). Capture the mouse for mouse look while playing and release it on pause, focus loss or Esc, so players can always get their cursor back.
                  Godot 4: Set `Input.mouse_mode` to `Input.MOUSE_MODE_CAPTURED` in play and `Input.MOUSE_MODE_VISIBLE` in menus.
                  ```gdscript
                  Input.mouse_mode = Input.MOUSE_MODE_CAPTURED
                  ```

                ## Feedback and juice

                What the player sees, hears and feels when something happens.

                - **Hit-stop** (convention). Freeze (or nearly freeze) the action for about 2-6 frames (0.03-0.1 s at 60 fps) when a strong hit lands, longer for heavier hits, so impacts feel weighty and the player sees the moment of contact.
                  Godot 4: Set `Engine.time_scale` to 0 and wait on `get_tree().create_timer(duration, true, false, true)` (its last argument ignores the time scale) before restoring it.
                  ```gdscript
                  Engine.time_scale = 0.0
                  await get_tree().create_timer(0.06, true, false, true).timeout
                  Engine.time_scale = 1.0
                  ```
                - **Shake sparingly** (rule-of-thumb). Keep screen shake for big, rare events (explosions, heavy hits, taking damage), short (about 0.1-0.5 s) and small, and never on every step or every shot of a rapid-fire weapon, because constant shake tires the eyes and hides the action.
                  Godot 4: Call the camera's add-trauma method from the explosion or hit handler with an amount that matches the event, never from per-frame code.
                - **Squash and stretch** (rule-of-thumb). Stretch the sprite on take-off (about 1.2 tall by 0.8 wide) and squash it on landing (about 1.3 wide by 0.7 tall), easing back over about 0.1-0.2 s and keeping the area roughly constant, so motion reads as weight and spring.
                  Godot 4: Tween the visual child's `scale` (never the body or its collision shape), with the sprite's origin at its feet.
                  Assumes: `var sprite: Sprite2D`
                  ```gdscript
                  create_tween().tween_property(sprite, "scale", Vector2.ONE, 0.15).from(Vector2(1.3, 0.7))
                  ```
                - **Particles on events** (rule-of-thumb). Burst small, short-lived particles (about 0.2-0.6 s) on take-off, landing, sharp turns and hits, because they make speed and contact visible even when the sprite barely changes.
                  Godot 4: Use a `GPUParticles2D` (or `CPUParticles2D` for small counts) with `one_shot` on and call `restart()` at the event.
                  Assumes: `var dust: GPUParticles2D`
                  ```gdscript
                  dust.global_position = global_position
                  dust.restart()
                  ```
                - **Sound on every action** (convention). Give every player action and impact a sound (jump, land, hit, pick-up, UI click) with a slight random pitch change of about ±5-10%, so repeated sounds don't feel mechanical.
                  Godot 4: Use an `AudioStreamRandomizer` stream (`random_pitch` above 1) or set the AudioStreamPlayer's `pitch_scale` with `randf_range` before `play()`.
                  Assumes: `var sfx: AudioStreamPlayer`
                  ```gdscript
                  sfx.pitch_scale = randf_range(0.93, 1.07)
                  sfx.play()
                  ```
                - **Follow-through, not wind-up** (convention). Put the expressive part of a player action into its follow-through, not before it: startup should be 0-3 frames for jumps and basic attacks, while long anticipation belongs on enemy attacks and deliberately heavy moves, because startup frames are felt as lag.
                  Godot 4: In an AnimationPlayer, apply the gameplay effect (velocity, hitbox) on the first frame with a Call Method track and let the remaining keys be follow-through.
                - **Knockback** (rule-of-thumb). Push whatever takes a hit away from the source (a short impulse that settles in about 0.1-0.3 s) and briefly reduce its control, so every hit has a visible direction and force.
                  Godot 4: Set the velocity away from the hit position and count a stun timer down by delta before reading input again.
                  Assumes: `const KNOCKBACK_SPEED := 400.0`; `var hit_from := Vector2.ZERO`; `var stun_left := 0.0`
                  ```gdscript
                  velocity = (global_position - hit_from).normalized() * KNOCKBACK_SPEED
                  stun_left = 0.2
                  ```
                - **Hit flash** (rule-of-thumb). Flash a damaged character white or brightly tinted for about 2-6 frames (0.03-0.1 s) on each hit, so the player knows at once that a hit landed and on whom.
                  Godot 4: Use a small canvas shader with a flash uniform set through `ShaderMaterial.set_shader_parameter`; `modulate` multiplies colours, so it can't turn dark pixels white.
                  Assumes: `var sprite: Sprite2D`
                  ```gdscript
                  (sprite.material as ShaderMaterial).set_shader_parameter("flash", 1.0)
                  ```
                - **Invulnerability after a hit** (convention). After the player takes damage, give about 0.5-1.5 s of invulnerability with a visible blink, so one mistake doesn't turn into several hits from the same source before the player can react.
                  Godot 4: Count an invulnerability timer down by delta, ignore damage while it is above zero and blink the sprite's `visible`.
                  Assumes: `var invuln_left := 0.0`; `var sprite: Sprite2D`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  invuln_left = maxf(invuln_left - delta, 0.0)
                  sprite.visible = invuln_left == 0.0 or fmod(invuln_left, 0.1) < 0.05
                  ```
                - **Ease-out motion** (convention). Animate UI and anything coming to rest with ease-out curves (fast start, soft stop), usually over 0.1-0.3 s for UI, because linear motion looks mechanical and long transitions make menus feel slow.
                  Godot 4: Use a Tween with `set_trans(Tween.TRANS_CUBIC)` and `set_ease(Tween.EASE_OUT)`.
                  Assumes: `var panel: Control`
                  ```gdscript
                  create_tween().tween_property(panel, "position:y", 0.0, 0.2).set_trans(Tween.TRANS_CUBIC).set_ease(Tween.EASE_OUT)
                  ```
                - **Feedback in proportion** (rule-of-thumb). Scale feedback to importance (a pick-up gets a small pop and sound; a boss kill gets hit-stop, shake, particles and a music sting), because if everything is loud nothing stands out and the screen becomes unreadable.
                  Godot 4: Route events through one feedback function that takes a weight and scales trauma, hit-stop length and particle amount from it.
                - **Shooting kick** (rule-of-thumb). Combine a small camera kick (about 0.5-2° up), a muzzle flash of 1-2 frames, a punchy sound and a recoil that recovers in 0.1-0.3 s, so firing feels powerful even before the shot lands.
                  Godot 4: Add the kick to a pivot's `rotation.x` and ease it back to 0 with an exp-based weight.
                  Assumes: `const RECOVER := 12.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  rotation.x = lerpf(rotation.x, 0.0, 1.0 - exp(-RECOVER * delta))
                  ```
                - **Rumble** (convention). Use short gamepad rumble pulses (about 0.1-0.3 s; the weak motor for small events, the strong one for heavy impacts) and let players turn rumble off, because constant vibration numbs and annoys.
                  Godot 4: Call `Input.start_joy_vibration(device, weak, strong, duration)`.
                  ```gdscript
                  Input.start_joy_vibration(0, 0.2, 0.6, 0.15)
                  ```
                - **Landing feedback** (rule-of-thumb). Mark every landing on the frame it happens with a sound, a small dust puff and a 0.1-0.2 s squash, scaled by the fall speed, because landings are where players judge whether a jump went right.
                  Godot 4: Detect the landing frame by comparing `is_on_floor()` with last frame's value, and use last frame's velocity.y as the impact speed.
                  Assumes: `var was_on_floor := false`
                  ```gdscript
                  var landed := is_on_floor() and not was_on_floor
                  was_on_floor = is_on_floor()
                  ```
                - **Slow motion** (rule-of-thumb). Use slow motion (a time scale around 0.2-0.5 for 0.3-1 s) only for rare climactic moments, and ease time back to normal, because frequent slow motion loses its impact and slows the game down.
                  Godot 4: Set `Engine.time_scale` and tween it back with a Tween that ignores the time scale (`Tween.set_ignore_time_scale`).
                  ```gdscript
                  Engine.time_scale = 0.3
                  create_tween().set_ignore_time_scale(true).tween_property(Engine, "time_scale", 1.0, 0.5)
                  ```

                ## Readability

                Whether the player can tell, at a glance, what matters.

                - **Telegraphing attacks** (convention). Telegraph every enemy attack with a distinct wind-up (pose, flash, sound) that lasts well beyond reaction time, roughly 0.3-1 s (shorter on hard difficulty, longer for big attacks), so dodging is a skill rather than luck.
                  Godot 4: Give the enemy a wind-up state with a one-shot Timer that plays the telegraph and only enables the hitbox on `Timer.timeout`.
                  Assumes: `var windup: Timer`
                  ```gdscript
                  windup.wait_time = 0.5
                  windup.one_shot = true
                  windup.start()
                  ```
                - **Distinct silhouettes** (convention). Give the player, each enemy type and each interactive object a silhouette that is recognisable as a solid black shape at gameplay size, because players identify things by outline first, at a glance and in motion.
                  Godot 4: Check it by temporarily setting `modulate = Color.BLACK` on the sprites, or by looking at a screenshot as flat shapes.
                  ```gdscript
                  modulate = Color.BLACK
                  ```
                - **Value contrast** (convention). Gameplay-relevant things (player, enemies, hazards, pick-ups, platforms) need clear brightness contrast with a background that is lower in contrast and saturation, so the playable layer stands out even in greyscale or for colour-blind players.
                  Godot 4: Check the screen in greyscale (a full-screen ColorRect with a luminance shader on a top CanvasLayer) and dim background layers with `modulate`.
                  ```gdscript
                  modulate = Color(0.7, 0.7, 0.8)
                  ```
                - **Consistent visual language** (convention). Keep one visual language: a colour, shape or effect always means the same thing (for example everything that hurts is red-orange and spiky, everything breakable shows the same cracks), so players learn the rules once and can trust them.
                  Godot 4: Keep the shared look in one place (a Theme, shared materials or a constant such as HAZARD_COLOR) instead of per-node colours.
                  ```gdscript
                  const HAZARD_COLOR := Color(1.0, 0.35, 0.1)
                  ```
                - **Forgiving hitboxes** (rule-of-thumb). Make the player's hurtbox smaller than its sprite (often 60-80% of it) and pick-ups' hitboxes larger, so near-misses go the player's way, which feels fair rather than cheap.
                  Godot 4: Use a separate Area2D hurtbox with its own smaller CollisionShape2D, apart from the body's collision shape used for walls.
                - **Readable projectiles** (rule-of-thumb). Make enemy projectiles contrast with everything else (bright, often with a dark outline), slow enough to be seen for at least about 0.3-0.5 s before they arrive, and different from the player's own shots, because players can only dodge what they can read.
                  Godot 4: Give enemy bullets their own material or `modulate`, their own collision layer, and a speed no higher than the spawn distance divided by the reaction time.
                - **State hysteresis** (measured; Godot task `state_machine_enemy`). Give AI decisions hysteresis (for example enter attack range under 1.5 m but leave it only beyond 2.0 m), so an enemy near a threshold doesn't flicker between states, which reads as a glitch and makes it unpredictable.
                  Godot 4: Use separate enter and exit distances in each state of an `enum State` machine.
                  Assumes: `enum State { IDLE, CHASE, ATTACK, RETURN }`; `var state: State = State.IDLE`; `var dist := 0.0`
                  ```gdscript
                  if state == State.CHASE and dist < 1.5: state = State.ATTACK
                  elif state == State.ATTACK and dist > 2.0: state = State.CHASE
                  ```
                - **Off-screen indicators** (convention). Point to important things that are off-screen (enemies about to attack, objectives) with markers at the screen edge, because players can't react to threats they can't see.
                  Godot 4: Project the target with `Camera3D.unproject_position` (check `Camera3D.is_position_behind` first) and clamp the marker to the visible rect.
                  Assumes: `var target_pos := Vector3.ZERO`
                  ```gdscript
                  var cam := get_viewport().get_camera_3d()
                  var screen_pos := cam.unproject_position(target_pos)
                  ```
                - **HUD that fits every screen** (convention). Anchor HUD elements to screen corners and edges and test at 16:9, 16:10 and 21:9, so nothing important is cropped or stranded on other displays.
                  Godot 4: Use Control anchor presets inside a CanvasLayer, and set `display/window/stretch/mode` to canvas_items and `display/window/stretch/aspect` to expand.
                  ```gdscript
                  set_anchors_preset(Control.PRESET_BOTTOM_LEFT)
                  ```
                - **Clear cause of damage** (convention). When the player takes damage or dies, make the cause obvious (what hit them and from where), because players accept deaths they understand and quit over ones they don't.
                  Godot 4: Pass the source along with the damage, for example `signal damaged(amount: int, source: Node)`, so effects and the death screen can point at it.
                  ```gdscript
                  signal damaged(amount: int, source: Node)
                  ```

                ## Physics setup

                Slopes, layers and masks, one-way platforms, fast objects.

                - **Walkable slope angle** (measured; Godot task `slope_3d`). Choose the steepest walkable slope on purpose (45° is Godot's default; 30-50° is typical) and remember that floor_max_angle is in radians, because 45 there means 45 radians and makes every wall a floor.
                  Godot 4: Set `floor_max_angle = deg_to_rad(45.0)` on the CharacterBody.
                  ```gdscript
                  floor_max_angle = deg_to_rad(45.0)
                  ```
                - **Standing still on slopes** (measured; Godot task `slope_3d`). A character standing still on a walkable slope should not slide down it, so keep floor_stop_on_slope on (Godot 4's default) instead of carrying over the Godot 3 habit of turning stop_on_slope off.
                  Godot 4: Leave `floor_stop_on_slope = true` on the CharacterBody.
                  ```gdscript
                  floor_stop_on_slope = true
                  ```
                - **Floor snap** (measured; Godot task `slope_3d`). Snap to the floor when walking down slopes and over bumps (a snap length of about 0.1-0.5 m in 3D), so the character stays grounded instead of launching off and bouncing, which also keeps `is_on_floor()` steady for jumping.
                  Godot 4: Set `floor_snap_length`; Godot skips the snap while the body moves up, so jumps still leave the ground.
                  ```gdscript
                  floor_snap_length = 0.3
                  ```
                - **Same speed up and down slopes** (rule-of-thumb). Keep horizontal speed the same uphill and downhill when slopes shouldn't change pace, because players read a slowdown on a gentle ramp as sticky controls.
                  Godot 4: Set `floor_constant_speed = true` on the CharacterBody.
                  ```gdscript
                  floor_constant_speed = true
                  ```
                - **Collision layer vs mask** (measured; Godot task `collision_layers`). A collision layer is what an object is and its mask is what it collides with or detects, and the Inspector numbers layers from 1 while the property stores bits, so layer 3 is the value 4 (1 << 2).
                  Godot 4: Use `set_collision_layer_value(3, true)` and `set_collision_mask_value(1, true)` with Inspector numbers, or bits like `collision_layer = 1 << 2`.
                  ```gdscript
                  collision_layer = 0
                  set_collision_layer_value(3, true)
                  set_collision_mask_value(1, true)
                  ```
                - **A layer plan** (convention). Plan named layers up front (world, player, enemies, pick-ups, projectiles…) and name them in Project Settings, because ad-hoc bits turn into 'why does this pass through that' bugs.
                  Godot 4: Name them under `layer_names/2d_physics/layer_1` and so on in Project Settings > Layer Names, and set masks per object type in one place.
                  ```gdscript
                  var layer_name: String = ProjectSettings.get_setting("layer_names/2d_physics/layer_1")
                  ```
                - **One-way platforms and drop-through** (convention; Godot task `one_way_platform_2d`). One-way platforms should block only from above, and dropping through one should switch off the player's mask for that layer for a moment (about 0.1-0.3 s) and switch it back on, never the platform's own layer, so the platform is solid again for everyone afterwards.
                  Godot 4: Turn on `CollisionShape2D.one_way_collision` for the platform's shape; drop with `set_collision_mask_value(2, false)` and turn it back on after a short Timer.
                  ```gdscript
                  set_collision_mask_value(2, false)
                  await get_tree().create_timer(0.2).timeout
                  set_collision_mask_value(2, true)
                  ```
                - **Fast objects tunnel** (measured). Anything that moves more than about half its own size per physics step needs a ray or shape cast or continuous collision detection, otherwise it can pass straight through walls and targets.
                  Godot 4: Use a `RayCast2D` or `PhysicsDirectSpaceState2D.intersect_ray` for hitscan shots, or `continuous_cd` on a fast RigidBody2D.
                  ```gdscript
                  continuous_cd = RigidBody2D.CCD_MODE_CAST_SHAPE
                  ```
                - **Character body for the player** (convention). Use a CharacterBody for a player you want tight control over and a RigidBody for things that should tumble and react, because a rigid-body player inherits bounce, friction and inertia that fight precise controls.
                  Godot 4: Player: `CharacterBody2D`/`CharacterBody3D` with `move_and_slide()`; crates and debris: `RigidBody2D`/`RigidBody3D` moved with `RigidBody2D.apply_central_impulse`.
                  ```gdscript
                  apply_central_impulse(Vector2(0, -300))
                  ```
                - **Pushing crates** (convention). A CharacterBody doesn't push rigid bodies by itself, so apply a small impulse to each rigid body it slides into, otherwise crates act like walls.
                  Godot 4: Loop over `get_slide_collision_count()` after `move_and_slide()` and push each RigidBody2D away from the contact normal.
                  Assumes: `const PUSH := 20.0`
                  ```gdscript
                  for i in get_slide_collision_count():
                  	var c := get_slide_collision(i)
                  	if c.get_collider() is RigidBody2D: (c.get_collider() as RigidBody2D).apply_central_impulse(-c.get_normal() * PUSH)
                  ```

                ## Performance feel

                Frame pacing, frame-rate independence and smooth rendering.

                - **Steady frame time** (convention). A steady frame time matters more than a high average: an even 60 fps feels smoother than 90 fps with spikes, because players notice a single long frame (say 50 ms) even when the average looks fine.
                  Godot 4: Watch frame time, not only FPS: the debugger's Monitors tab, or `Performance.get_monitor(Performance.TIME_PROCESS)` in a debug overlay.
                  ```gdscript
                  var frame_ms := Performance.get_monitor(Performance.TIME_PROCESS) * 1000.0
                  ```
                - **Physics interpolation** (convention). Turn on physics interpolation when physics runs at a fixed 60 Hz but screens refresh at 120-240 Hz, so bodies render smoothly between physics steps instead of stuttering, and reset it after a teleport.
                  Godot 4: Enable `physics/common/physics_interpolation` in Project Settings and call `reset_physics_interpolation()` on a node after moving it instantly.
                  ```gdscript
                  reset_physics_interpolation()
                  ```
                - **Scale changes by delta** (measured; Godot task `framerate_independent_2d`). Scale every per-second change by delta (speed changes, timers, decays) and never apply a fixed amount or a fixed lerp weight per frame, so the game plays the same at 30, 60 or 144 Hz.
                  Godot 4: Write `velocity = velocity.move_toward(target_velocity, ACCELERATION * delta)` in `_physics_process(delta)`.
                  Assumes: `const ACCELERATION := 1200.0`; `var target_velocity := Vector2.ZERO`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  velocity = velocity.move_toward(target_velocity, ACCELERATION * delta)
                  ```
                - **Timers in game time** (measured; Godot task `cooldown_timer`). Count cooldowns and windows in game seconds (delta or a Timer node), never in frames or wall-clock time, so they last the same at 30, 60 or 144 ticks per second, slow down with the time scale and stop while paused.
                  Godot 4: Use a one-shot Timer started on use, or count down with `maxf(cooldown_left - delta, 0.0)`; Timers stop while the tree is paused unless their `process_mode` says otherwise.
                  Assumes: `var cooldown_left := 0.0`; `var delta := 1.0 / 60.0`
                  ```gdscript
                  cooldown_left = maxf(cooldown_left - delta, 0.0)
                  var ready_to_fire := cooldown_left == 0.0
                  ```
                - **Camera in step with its target** (convention). Move the camera in the same loop as what it follows (both in the physics step), or rely on physics interpolation, because a camera updated at 144 Hz chasing a body moved at 60 Hz makes the body jitter.
                  Godot 4: For a Camera2D following a physics body without interpolation, set `process_callback` to `Camera2D.CAMERA2D_PROCESS_PHYSICS`; a scripted camera follows in `_physics_process`.
                  ```gdscript
                  process_callback = Camera2D.CAMERA2D_PROCESS_PHYSICS
                  ```
                - **Physics tick rate** (measured). For fast action games, consider a 120 Hz physics rate, because it halves the worst-case delay from input to movement (about 8 ms per step instead of 17 ms) and reduces tunnelling, at the cost of CPU time.
                  Godot 4: Set `Engine.physics_ticks_per_second = 120` (or the Physics Ticks per Second project setting); code scaled by delta keeps working.
                  ```gdscript
                  Engine.physics_ticks_per_second = 120
                  ```
                - **VSync and latency** (convention). VSync removes tearing but can add one or two frames of input latency (17-33 ms at 60 Hz), so keep it on by default and offer an option and a frame-rate cap for players who prefer responsiveness.
                  Godot 4: Use `DisplayServer.window_set_vsync_mode(DisplayServer.VSYNC_ADAPTIVE)` (or the vsync_mode project setting) and `Engine.max_fps`.
                  ```gdscript
                  DisplayServer.window_set_vsync_mode(DisplayServer.VSYNC_ADAPTIVE)
                  Engine.max_fps = 144
                  ```
                - **No hitch on first use** (rule-of-thumb). Load scenes and effects that spawn mid-action (bullets, hit effects) ahead of time and show new effects once during loading, so the first explosion doesn't stall the game (a 50 ms hitch is easy to feel).
                  Godot 4: Use `preload` for scenes spawned often, keep frequently spawned nodes in a pool instead of `queue_free()`, and play each particle effect once behind the loading screen.

                ## Level and difficulty

                Teaching, pacing, checkpoints and retries.

                - **Teach, test, twist** (convention). Introduce each mechanic in a safe space (teach), then ask the player to use it under light pressure (test), then combine it with something else or change the context (twist), so players learn by doing without text tutorials.
                  Godot 4: Build levels from small scenes (one PackedScene per challenge) so teach, test and twist rooms can be reordered and playtested on their own.
                - **Safe first encounter** (convention). The first time a hazard appears, let the player see it before it can hurt them (or make the first hit cheap), so the lesson is 'that is dangerous' and not 'I died for no reason'.
                  Godot 4: Place the first instance where the camera reveals it from a safe spot.
                - **Sawtooth difficulty** (convention). Raise difficulty in a sawtooth (tension builds, then a rest or reward, then a slightly higher peak) rather than a straight line, because constant escalation exhausts players and flat stretches bore them.
                  Godot 4: Drive it from data: an exported Curve sampled by progress with `Curve.sample` (Godot 3's `interpolate` is gone).
                  ```gdscript
                  @export var difficulty: Curve
                  var level_difficulty := difficulty.sample(0.5)
                  ```
                - **Checkpoint spacing** (rule-of-thumb). Space checkpoints so a death costs at most about 1-3 minutes of replay (less in hard sections), because repeating long easy stretches to retry one hard part is punishment, not challenge.
                  Godot 4: Store the checkpoint position when the player passes it and respawn there; save it under user:// if it must survive quitting.
                - **Fast retry** (rule-of-thumb). Get the player from death back to control fast, under about 1 s in precision platformers and a few seconds elsewhere, with nothing unskippable, because waiting turns failure into frustration.
                  Godot 4: Reset the player in place, or call `get_tree().reload_current_scene()` right after a short death effect.
                  ```gdscript
                  get_tree().reload_current_scene()
                  ```
                - **Playtest with fresh eyes** (convention). Playtest with people who haven't seen the game, watch without explaining and note where they hesitate, die or get lost (3-5 fresh players reveal most problems), because the developer can no longer see what is unclear.
                  Godot 4: Log deaths and positions to a file under user:// for heatmaps, and show `Engine.get_frames_per_second()` in a debug overlay while testing.
                  ```gdscript
                  var fps := Engine.get_frames_per_second()
                  ```
                - **Guide with the level** (convention). Guide players with level geometry, light and colour (light leads the eye, open spaces read as safe, narrow ones as tense) rather than arrows and text, so the way forward feels discovered rather than dictated.
                  Godot 4: Light the path with PointLight2D or OmniLight3D and contrasting colours, and push unimportant areas back with the WorldEnvironment's fog.

                ## Accessibility

                Options that let more people play.

                - **Subtitles and captions** (convention). Offer subtitles for all speech and captions for important sounds, with speaker names, a background box for contrast and a size option, because many players play muted or are hard of hearing.
                  Godot 4: Use a Label with `autowrap_mode` set to `TextServer.AUTOWRAP_WORD_SMART` in a PanelContainer on a top CanvasLayer, sized from a setting.
                  ```gdscript
                  autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
                  ```
                - **Never colour alone** (convention). Never use colour as the only cue (add a shape, icon, pattern or text) and avoid red/green-only distinctions, because about 1 in 12 men and 1 in 200 women have some colour-vision deficiency.
                  Godot 4: Give team or state markers distinct icons or outlines as well as `modulate` colours, and test with a desaturating shader.
                - **Hold or toggle** (convention). Offer toggle as an alternative to hold for sustained actions (sprint, aim, crouch, block), because holding a button for long periods is painful or impossible for some players.
                  Godot 4: Flip a flag on each press when the toggle setting is on, otherwise follow `Input.is_action_pressed`.
                  Assumes: `var toggle_sprint := false`; `var sprinting := false`; `var event: InputEvent = InputEventKey.new()`
                  ```gdscript
                  if toggle_sprint and event.is_action_pressed("sprint"): sprinting = not sprinting
                  elif not toggle_sprint: sprinting = Input.is_action_pressed("sprint")
                  ```
                - **Reduce camera motion** (convention). Provide a screen-shake strength slider (0-100%) and options to reduce camera motion (head bob, sway, motion blur), because these cause motion sickness and headaches for some players.
                  Godot 4: Multiply added trauma by the saved setting before applying it.
                  Assumes: `var trauma := 0.0`; `var amount := 0.5`; `var shake_setting := 1.0`
                  ```gdscript
                  trauma = minf(trauma + amount * shake_setting, 1.0)
                  ```
                - **Limit flashing** (convention). Avoid full-screen flashes faster than 3 per second and large saturated red flashes, and offer a reduce-flashing option, because rapid flashing can trigger seizures in photosensitive players.
                  Godot 4: Put a cooldown of at least 0.34 s between flash effects and lower their strength when the setting is on.
                - **Scalable text** (convention). Let players scale UI text and the HUD (for example 80-200%) and keep the default text readable from a couch on a TV, because small text is among the most common accessibility complaints.
                  Godot 4: Change `Window.content_scale_factor` (via `get_window()`) for the whole UI, or `Theme.default_font_size` for text.
                  ```gdscript
                  get_window().content_scale_factor = 1.5
                  ```
                - **Assist options** (convention). Offer assist options (a slower game speed such as 50-90%, extra health, invincibility, skipping a section), described neutrally, so players who can't meet the default challenge can still finish the game.
                  Godot 4: For game speed set `Engine.time_scale` from the setting; everything already scaled by delta slows evenly.
                  ```gdscript
                  Engine.time_scale = 0.8
                  ```
                - **Settings that stick** (convention). Save control and accessibility settings the moment they change and apply them before the first screen, so players who need them never have to play without them.
                  Godot 4: Write them with a `ConfigFile` to user://settings.cfg and load it in an autoload's `_ready()`.
                  ```gdscript
                  var cfg := ConfigFile.new()
                  cfg.set_value("access", "shake", 0.5)
                  cfg.save("user://settings.cfg")
                  ```
                - **Pause any time** (convention). Let players pause at any moment, cutscenes included, and make sure timers, cooldowns and animations stop too, because real life interrupts and some players need breaks.
                  Godot 4: Set `get_tree().paused = true` and give the pause menu `process_mode = Node.PROCESS_MODE_WHEN_PAUSED`.
                  ```gdscript
                  get_tree().paused = true
                  process_mode = Node.PROCESS_MODE_WHEN_PAUSED
                  ```
                """,
        },
    };
}
