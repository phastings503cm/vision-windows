namespace Vision.Core;

// MARK: - Builtin skill: godot-4-gameplay
//
// Ported from the Mac's BuiltinSkillsWorkshop.swift, where it was generated from the skill folder
// (SKILL.md plus bundled files). Every GDScript file here was run on Godot 4.8 headless: the parse
// check passes, movement_check.gd passes the good scripts and fails the classic mistakes
// (body-relative movement, 2D up as +Y, Godot 3 code), and framerate_check.gd passes them at
// 30/60/144 physics ticks and fails a missing delta or a constant lerp weight. Every snippet in
// godot-habits.md passes the parse check. The text is the Mac's, except where Windows finds and
// runs Godot differently (the _console.exe build, PowerShell's call operator). The GDScript is
// tab-indented, as Godot writes it: keep the tabs.

public static partial class BuiltinSkills
{
    // MARK: - godot-4-gameplay

    public static BuiltinSkill GodotGameplay { get; } = new("godot-4-gameplay",
        """
        ---
        name: godot-4-gameplay
        description: >-
          Use whenever you write or fix Godot 4 GDScript: player movement, jumps and game
          feel, Input Map, cameras (follow, shake, first/third-person), collision layers,
          slopes, signals, save files, a game's look. Godot's axes, Godot 3 to 4 renames,
          frame-rate habits, headless checks that prove it works.
        ---

        # Goal

        Godot code that runs on Godot 4 the first time and moves the way the keys say,
        from the player's point of view. Use the verified files next to this skill as
        the starting point, and prove the result with Godot before you call it done.

        # Directions: the rules models get wrong

        - **3D forward is -Z.** A node looks along its `-basis.z` (`Vector3.FORWARD`).
          Right is `+basis.x`, up is `+Y`. Units are metres.
        - **Imported character models usually face +Z** (`Vector3.MODEL_FRONT`), the
          opposite of a camera. If a character walks backwards, turn the *Model child*
          180° (or use `look_at(target, Vector3.UP, true)`), never the body or the input.
        - **2D +Y is DOWN the screen.** Up is `Vector2(0, -1)`. A jump is a negative
          y velocity, and gravity adds to y. `Input.get_vector(left, right, up, down)`
          already returns up as -Y in 2D, so don't flip it.
        - **`Input.get_vector("move_left", "move_right", "move_forward", "move_back")`
          gives forward as NEGATIVE y.** In 3D that maps straight onto -Z:
          `Vector3(input.x, 0, input.y)`.
        - **Move relative to the camera, not the body**, whenever the camera can turn
          separately from the body (third-person, orbit and isometric cameras). Rotate the
          input by the camera's *yaw only*:
          `Basis(Vector3.UP, pivot.global_rotation.y) * Vector3(input.x, 0, input.y)`.
          Using `transform.basis` (the body's own basis) is the classic bug: W goes
          where the body faces, not where the camera looks.
        - **First-person:** the body turns left/right and the head (camera parent) turns
          up/down only. Then `transform.basis * Vector3(input.x, 0, input.y)` is correct.
        - **Clamp pitch** (`clampf(head.rotation.x, deg_to_rad(-89), deg_to_rad(89))`)
          so the view can't flip over. Mouse look reads `InputEventMouseMotion.relative`
          in `_unhandled_input`, only while `Input.mouse_mode == MOUSE_MODE_CAPTURED`.
        - **Face the movement:** rotate the visual Model child, not the body, with
          `lerp_angle` toward `atan2(-dir.x, -dir.z)` (for a model whose front is -Z).
        - **Gravity** comes from `ProjectSettings.get_setting("physics/3d/default_gravity")`
          (or `physics/2d/...`). Only add it when `not is_on_floor()`.
        - **`move_and_slide()` takes no arguments in Godot 4.** Set the `velocity`
          property first. `up_direction` defaults to `Vector3.UP`.

        # Habits that make Godot code right

        `read_file` the bundled `godot-habits.md` for each one as wrong code, right code
        and why (with measured numbers). In short:
        - **Frame rate.** Rates are per second, times `delta`. `velocity` is units per
          second and `move_and_slide()` applies delta itself: never `velocity * delta`
          before it. Smooth toward a target with `lerp(a, b, 1.0 - exp(-k * delta))`,
          never a constant weight like `0.1` per frame (same for `lerp_angle`). Timers,
          cooldowns and coyote time count seconds (`t -= delta`), not frames. Bodies move
          in `_physics_process`. Mouse motion is already a distance: no delta.
        - **Game feel.** Coyote time ~0.1 s, jump buffer ~0.1 s, variable jump (release
          while rising: `velocity.y *= 0.45`), fall gravity x1.5-2.5, and
          `move_toward(velocity.x, axis * max_speed, accel * delta)` for acceleration
          and friction. A jump sets velocity once: no delta.
        - **Cameras.** Follow with the exp weight; the camera is not a child of the player
          (or set `top_level = true`). `spring_arm.add_excluded_object(get_rid())` (or a
          mask without the player's layer), else the camera snaps into the player.
          Camera2D `limit_*` are pixels (cells x `tile_set.tile_size`). Shake = trauma²,
          trauma decays per second, and the offset returns exactly to rest.
        - **Physics.** Slopes: `floor_max_angle`, `floor_snap_length` (2D px, 3D m; the
          1 px default leaves the ground running downhill), `floor_stop_on_slope`.
          Godot 4 skips snapping during a jump: don't zero it. One-way platforms:
          `one_way_collision` on a CollisionShape2D (2D only), on their own layer; drop
          through with `set_collision_mask_value(layer, false)` for ~0.25 s. Layer N is
          the bit `1 << (N - 1)`: `collision_mask = 3` means layers 1 AND 2, so use
          `set_collision_mask_value(3, true)`.
        - **Architecture.** Call down, signal up (`signal died`, `died.emit()`, the parent
          connects). A `.tres` is shared by every node that loads it: keep per-instance
          state on the node, or `duplicate()` it. Save with `FileAccess.store_var`,
          `var_to_str` or `ConfigFile`: JSON turns ints into floats and Vector2 into a
          string. State machines: `enum` + `match`, two thresholds so they don't
          flicker. Cooldowns: a one-shot `Timer` or seconds.
        - **Typed GDScript.** Type variables, parameters and returns
          (`func hit(amount: int) -> void`), `:=` when the value's type is known, `200.0`
          for floats (`var speed := 200` is an int).

        # Input

        Use named Input Map actions (`move_forward`, `move_back`, `move_left`,
        `move_right`, `jump`), never raw keys in gameplay code. Bind them in Project >
        Project Settings > Input Map, using *physical* keys so WASD stays in the same
        place on AZERTY keyboards. `input_setup.gd` creates them in code for prototypes.

        # Starting points (verified on Godot 4.8 with the movement check)

        `read_file` the one you need from this skill's folder:
        - `third_person.gd`: a camera pivot that orbits, camera-relative WASD, the model
          turns to face the movement, jump, mouse look with clamp.
        - `first_person.gd`: the body yaws, the head pitches with a clamp.
        - `topdown2d.gd`: 8-way 2D movement, with up as -Y.
        - `platformer2d.gd`: side view, gravity, jump, sprite flip.
        - `platformer2d_feel.gd`: coyote time, jump buffer, variable jump, faster fall,
          acceleration and friction (verified: coyote, buffer, tap vs held jump).
        - `follow_camera_3d.gd`: smooth follow, the same at 30/60/144 Hz.
        - `screen_shake_2d.gd`: Camera2D trauma shake that settles exactly.
        - `save_game.gd`: save/load that keeps Vector2 and int (an autoload).
        - `input_setup.gd`: WASD + Space actions created in code.
        Each starts with a comment showing the scene tree it expects. Adapt node names
        to the user's scene rather than renaming their nodes.

        # Godot 3 code is the other big failure

        Never write `onready var`, `export var`, `yield(`, `KinematicBody`,
        `move_and_slide(velocity, ...)`, `connect("sig", self, "m")`, `setget`,
        `instance()`, `deg2rad`, `rand_range`. `read_file` the bundled `godot3-to-4.md`
        for the full rename table when you touch older code or tutorials.

        # Prove it with Godot

        1. Parse check (fast, no window):
           `<godot> --headless --path <project> --check-only --script res://player.gd`
           Clean output means it parses. A `Parse Error` names the line.
        2. Movement check: it presses each key with the camera turned 0°, 90°, 180°
           and -45°, then checks the body moved where the camera says:
           `<godot> --headless --path <project> --script <this skill's folder>/movement_check.gd -- res://player.tscn`
           Add `fps` or `tps` after the scene if it guesses the turning node wrong, and
           four action names (`up,down,left,right`) if the project uses other names.
           It prints PASS/FAIL per key and a final `RESULT {json}`. Exit 0 means every check
           passed. A bare `.gd` also works: it builds the child nodes the script names.
        3. Frame-rate check: holds a key at 30, 60 and 144 physics ticks for the same
           time and compares how far the player got (catches a missing delta, constant
           lerp weights, frame counters):
           `<godot> --headless --path <project> --script <this skill's folder>/framerate_check.gd -- res://player.tscn [action] [seconds]`
           Default action `move_right` (2D) or `move_forward` (3D); an action named
           `jump` compares jump height. PASS within 5% (jumps 10%), `RESULT {json}`, exit 0.
        4. Only claim the controls work after these checks pass. Show the user the
           FAIL lines if they don't, then fix the cause (usually the basis or a
           missing delta).

        Find the Godot binary: `godot` or `godot4` on PATH, else the unzipped
        `Godot_v4.x-stable_win64_console.exe` (the `godot-debugging` skill lists where
        to look). Use the `_console.exe`: the plain `.exe` prints nothing, so a parse
        error or a FAIL line would never reach you. In PowerShell a quoted path needs
        the call operator, so `<godot>` above becomes, for example,
        `& 'C:\Tools\Godot\Godot_v4.4-stable_win64_console.exe' --headless ...`.
        For running the game interactively, follow the `godot-debugging` skill.

        # Art and style

        `read_file` the bundled `art-and-style.md` before you set up the look of a 2D or 3D
        game: pixel-art settings, stretch modes, WorldEnvironment and lighting,
        materials, toon shading, and why a scene can look fine in the editor but flat
        in the game.
        """)
    {
        Files = new Dictionary<string, string>
        {
            ["third_person.gd"] = """
                extends CharacterBody3D
                ## Third-person character: WASD moves relative to the CAMERA, the body turns to face where it moves.
                ## Scene: CharacterBody3D (this) > CollisionShape3D, Model (Node3D with the mesh), CameraPivot (Node3D) > SpringArm3D > Camera3D

                const SPEED := 5.0
                const JUMP_VELOCITY := 4.5
                const TURN_SPEED := 10.0
                const MOUSE_SENSITIVITY := 0.003

                @onready var pivot: Node3D = $CameraPivot
                @onready var spring_arm: SpringArm3D = $CameraPivot/SpringArm3D
                @onready var model: Node3D = $Model

                var gravity: float = ProjectSettings.get_setting("physics/3d/default_gravity")

                func _ready() -> void:
                	# Without this the arm hits the player's own capsule and the camera snaps into its head.
                	spring_arm.add_excluded_object(get_rid())
                	Input.mouse_mode = Input.MOUSE_MODE_CAPTURED

                func _unhandled_input(event: InputEvent) -> void:
                	if event is InputEventMouseMotion and Input.mouse_mode == Input.MOUSE_MODE_CAPTURED:
                		pivot.rotate_y(-event.relative.x * MOUSE_SENSITIVITY)
                		pivot.rotation.x = clampf(pivot.rotation.x - event.relative.y * MOUSE_SENSITIVITY, deg_to_rad(-70.0), deg_to_rad(30.0))
                	if event.is_action_pressed("ui_cancel"):
                		Input.mouse_mode = Input.MOUSE_MODE_VISIBLE

                func _physics_process(delta: float) -> void:
                	if not is_on_floor():
                		velocity.y -= gravity * delta
                	if Input.is_action_just_pressed("jump") and is_on_floor():
                		velocity.y = JUMP_VELOCITY

                	# x = left/right, y = forward/back. get_vector returns forward as NEGATIVE y.
                	var input := Input.get_vector("move_left", "move_right", "move_forward", "move_back")
                	# Camera-relative: use the pivot's yaw only, so looking down doesn't slow you.
                	var direction := (Basis(Vector3.UP, pivot.global_rotation.y) * Vector3(input.x, 0.0, input.y)).normalized()
                	if direction:
                		velocity.x = direction.x * SPEED
                		velocity.z = direction.z * SPEED
                		# Godot's forward is -Z: rotate the model so its -Z points along the movement.
                		var target_yaw := atan2(-direction.x, -direction.z)
                		# 1 - exp(-k * delta): the same turn per second at any frame rate.
                		model.rotation.y = lerp_angle(model.rotation.y, target_yaw, 1.0 - exp(-TURN_SPEED * delta))
                	else:
                		velocity.x = move_toward(velocity.x, 0.0, SPEED)
                		velocity.z = move_toward(velocity.z, 0.0, SPEED)
                	move_and_slide()
                """,
            ["first_person.gd"] = """
                extends CharacterBody3D
                ## First-person: the body yaws (left/right), the head pitches (up/down) with a clamp.
                ## Scene: CharacterBody3D (this) > CollisionShape3D, Head (Node3D) > Camera3D

                const SPEED := 5.0
                const MOUSE_SENSITIVITY := 0.002

                @onready var head: Node3D = $Head

                var gravity: float = ProjectSettings.get_setting("physics/3d/default_gravity")

                func _ready() -> void:
                	Input.mouse_mode = Input.MOUSE_MODE_CAPTURED

                func _unhandled_input(event: InputEvent) -> void:
                	if event is InputEventMouseMotion and Input.mouse_mode == Input.MOUSE_MODE_CAPTURED:
                		rotate_y(-event.relative.x * MOUSE_SENSITIVITY)
                		head.rotation.x = clampf(head.rotation.x - event.relative.y * MOUSE_SENSITIVITY, deg_to_rad(-89.0), deg_to_rad(89.0))

                func _physics_process(delta: float) -> void:
                	if not is_on_floor():
                		velocity.y -= gravity * delta
                	var input := Input.get_vector("move_left", "move_right", "move_forward", "move_back")
                	# The body itself carries the yaw here, so its basis IS the camera's ground direction.
                	var direction := (transform.basis * Vector3(input.x, 0.0, input.y)).normalized()
                	velocity.x = direction.x * SPEED
                	velocity.z = direction.z * SPEED
                	move_and_slide()
                """,
            ["topdown2d.gd"] = """
                extends CharacterBody2D
                ## Top-down 2D: in 2D, +Y points DOWN the screen, so "up" is negative Y.

                const SPEED := 200.0

                func _physics_process(_delta: float) -> void:
                	# get_vector already gives up = (0, -1), matching 2D screen space. Don't flip it.
                	var input := Input.get_vector("move_left", "move_right", "move_up", "move_down")
                	velocity = input * SPEED
                	move_and_slide()
                	if input != Vector2.ZERO:
                		rotation = input.angle()   # sprite drawn facing +X (right)
                """,
            ["platformer2d.gd"] = """
                extends CharacterBody2D
                ## Side-view platformer: gravity pulls toward +Y (down); a jump is a NEGATIVE y velocity.
                ## Scene: CharacterBody2D (this) > CollisionShape2D, Sprite2D

                const SPEED := 220.0
                const JUMP_VELOCITY := -420.0

                @onready var sprite: Sprite2D = $Sprite2D

                var gravity: float = ProjectSettings.get_setting("physics/2d/default_gravity")

                func _physics_process(delta: float) -> void:
                	if not is_on_floor():
                		velocity.y += gravity * delta
                	if Input.is_action_just_pressed("jump") and is_on_floor():
                		velocity.y = JUMP_VELOCITY
                	var axis := Input.get_axis("move_left", "move_right")
                	if axis:
                		velocity.x = axis * SPEED
                	else:
                		velocity.x = move_toward(velocity.x, 0.0, SPEED)
                	move_and_slide()
                	if axis:
                		sprite.flip_h = axis < 0.0
                """,
            ["input_setup.gd"] = """
                extends Node
                ## Prototype-only: create WASD actions in code when the project has no Input Map yet.
                ## For a real project, add them in Project > Project Settings > Input Map instead.

                func _ready() -> void:
                	_bind("move_forward", KEY_W)
                	_bind("move_back", KEY_S)
                	_bind("move_left", KEY_A)
                	_bind("move_right", KEY_D)
                	_bind("jump", KEY_SPACE)

                func _bind(action: StringName, key: Key) -> void:
                	if not InputMap.has_action(action):
                		InputMap.add_action(action)
                	var ev := InputEventKey.new()
                	ev.physical_keycode = key   # physical = same place on AZERTY/QWERTZ keyboards
                	InputMap.action_add_event(action, ev)
                """,
            ["platformer2d_feel.gd"] = """
                extends CharacterBody2D
                ## Side-view platformer with game feel: coyote time, jump buffer, variable jump height,
                ## faster fall, acceleration and friction. Every rate is per SECOND and every timer counts
                ## seconds, so it plays the same at 30, 60 or 144 physics ticks.
                ## Scene: CharacterBody2D (this) > CollisionShape2D, Sprite2D
                ## Input Map: move_left, move_right, jump. 2D +Y is DOWN: a jump is a NEGATIVE y velocity.

                @export var max_speed: float = 220.0        # px/s
                @export var acceleration: float = 1800.0    # px/s² while a key is held (on the floor)
                @export var friction: float = 2400.0        # px/s² when no key is held (on the floor)
                @export var air_control: float = 0.6        # fraction of acceleration/friction in the air
                @export var jump_velocity: float = -420.0   # px/s; negative = up
                @export var coyote_time: float = 0.1        # s after running off a ledge when jump still works
                @export var jump_buffer_time: float = 0.1   # s a jump pressed just before landing is remembered
                @export var jump_cut: float = 0.45          # letting go of jump while rising keeps this much of the speed
                @export var fall_gravity_scale: float = 1.7 # falling pulls harder than rising: a snappier arc
                @export var max_fall_speed: float = 900.0   # px/s

                @onready var sprite: Sprite2D = $Sprite2D

                var gravity: float = ProjectSettings.get_setting("physics/2d/default_gravity")
                var coyote_left: float = 0.0   # seconds, never frames
                var buffer_left: float = 0.0

                func _physics_process(delta: float) -> void:
                	_update_timers(delta)
                	_apply_gravity(delta)
                	_try_jump()
                	_move_horizontally(delta)
                	move_and_slide()

                func _update_timers(delta: float) -> void:
                	if is_on_floor():
                		coyote_left = coyote_time
                	else:
                		coyote_left = maxf(coyote_left - delta, 0.0)
                	if Input.is_action_just_pressed("jump"):
                		buffer_left = jump_buffer_time
                	else:
                		buffer_left = maxf(buffer_left - delta, 0.0)

                func _apply_gravity(delta: float) -> void:
                	if is_on_floor():
                		return
                	var g := gravity
                	if velocity.y > 0.0:   # +Y is down: falling
                		g *= fall_gravity_scale
                	velocity.y = minf(velocity.y + g * delta, max_fall_speed)

                func _try_jump() -> void:
                	# A buffered press fires as soon as the body is on the floor or still inside coyote time.
                	if buffer_left > 0.0 and coyote_left > 0.0:
                		velocity.y = jump_velocity   # an instant change: no delta here
                		buffer_left = 0.0
                		coyote_left = 0.0
                		if not Input.is_action_pressed("jump"):
                			velocity.y *= jump_cut   # a buffered tap that was already let go: a short hop
                	# Variable height: releasing jump early cuts the rise short.
                	if Input.is_action_just_released("jump") and velocity.y < 0.0:
                		velocity.y *= jump_cut

                func _move_horizontally(delta: float) -> void:
                	var axis := Input.get_axis("move_left", "move_right")
                	var rate := acceleration if axis != 0.0 else friction
                	if not is_on_floor():
                		rate *= air_control
                	# move_toward with rate * delta: the same speed-up in one second at any frame rate.
                	velocity.x = move_toward(velocity.x, axis * max_speed, rate * delta)
                	if axis != 0.0:
                		sprite.flip_h = axis < 0.0
                """,
            ["follow_camera_3d.gd"] = """
                extends Camera3D
                ## Smooth follow camera: eases toward the target with an exponential weight, so it closes the
                ## same share of the gap per SECOND at 30, 60 or 144 Hz. (A constant weight such as
                ## lerp(a, b, 0.1) every frame moves faster at higher frame rates.)
                ## Scene: Level (Node3D) > Player (CharacterBody3D), FollowCamera (Camera3D, this)
                ##   The camera is NOT a child of the player (a child follows rigidly, with no smoothing).
                ##   To keep it inside the player scene instead, set top_level = true on it.
                ##   Assign `target` in the Inspector (the player, or a Marker3D on it).

                @export var target: Node3D
                @export var offset: Vector3 = Vector3(0.0, 4.0, 7.0)   # world space: above and behind (+Z)
                @export var smoothing: float = 5.0   # 1/s; higher is snappier (63% of the gap closes in 1/smoothing s)
                @export var look_smoothing: float = 10.0
                @export var look_at_target: bool = true

                var _look_point: Vector3

                func _ready() -> void:
                	if target != null:
                		global_position = target.global_position + offset
                		_look_point = target.global_position

                # The target moves in _physics_process, so follow it there too (no jitter).
                # With physics interpolation on (Project Settings > Physics > Common), use _process instead.
                func _physics_process(delta: float) -> void:
                	if target == null:
                		return
                	var goal := target.global_position + offset
                	global_position = global_position.lerp(goal, 1.0 - exp(-smoothing * delta))
                	if look_at_target:
                		_look_point = _look_point.lerp(target.global_position, 1.0 - exp(-look_smoothing * delta))
                		var to_target := _look_point - global_position
                		# look_at fails when the direction is zero or parallel to UP.
                		if to_target.length_squared() > 0.0001 and absf(to_target.normalized().dot(Vector3.UP)) < 0.999:
                			look_at(_look_point, Vector3.UP)
                """,
            ["screen_shake_2d.gd"] = """
                extends Camera2D
                ## Screen shake with "trauma": each hit adds trauma (0..1), the shake is trauma² (small hits
                ## barely shake, big ones really do), and trauma decays per SECOND, so the camera always comes
                ## back to exactly where it rests.
                ## Scene: Player (CharacterBody2D) > Camera2D (this). Call add_trauma(0.4) on a hit, 0.8 on an explosion.
                ## Rotation shake needs ignore_rotation = false on this camera; leave max_roll at 0 otherwise.

                @export var decay: float = 1.6                       # trauma lost per second: a full shake lasts ~0.6 s
                @export var max_offset: Vector2 = Vector2(18.0, 14.0)   # px at trauma 1
                @export var max_roll: float = 0.0                    # radians at trauma 1 (try 0.05)
                @export var frequency: float = 18.0                  # how fast the shake wobbles

                var trauma: float = 0.0
                var _rest_offset: Vector2
                var _rest_rotation: float
                var _time: float = 0.0
                var _noise := FastNoiseLite.new()

                func _ready() -> void:
                	_rest_offset = offset
                	_rest_rotation = rotation
                	_noise.seed = randi()
                	_noise.frequency = 1.0

                func add_trauma(amount: float) -> void:
                	trauma = clampf(trauma + amount, 0.0, 1.0)

                func _process(delta: float) -> void:
                	if trauma <= 0.0:
                		return
                	trauma = maxf(trauma - decay * delta, 0.0)
                	if trauma == 0.0:
                		# Back to the exact rest pose: no drift left behind.
                		offset = _rest_offset
                		rotation = _rest_rotation
                		return
                	_time += delta
                	var shake := trauma * trauma
                	var t := _time * frequency
                	var wobble := Vector2(_noise.get_noise_2d(t, 0.0), _noise.get_noise_2d(0.0, t))
                	offset = _rest_offset + max_offset * shake * wobble
                	rotation = _rest_rotation + max_roll * shake * _noise.get_noise_2d(t, t)
                """,
            ["save_game.gd"] = """
                extends Node
                ## Save and load game state without losing types: Vector2 stays Vector2, int stays int.
                ## Scene: none. Add this script as an autoload named SaveGame (Project Settings > Globals > Autoload),
                ##   then call SaveGame.save_game({...}) and SaveGame.load_game() from anywhere.
                ## FileAccess.store_var/get_var keep every built-in type (Vector2/3, Color, int vs float, nested
                ## Arrays and Dictionaries). JSON does not: it turns ints into floats and Vector2(3, 4) into the
                ## string "(3, 4)". Use ConfigFile for settings, var_to_str/str_to_var for a readable text save.

                const SAVE_PATH := "user://savegame.dat"
                const SETTINGS_PATH := "user://settings.cfg"
                const SAVE_VERSION := 1

                func save_game(data: Dictionary) -> Error:
                	var file := FileAccess.open(SAVE_PATH, FileAccess.WRITE)
                	if file == null:
                		return FileAccess.get_open_error()
                	file.store_var({"version": SAVE_VERSION, "data": data})
                	return OK

                ## Returns {} when there's no save or it's from another version. Read values with a typed default:
                ##   var pos: Vector2 = data.get("position", Vector2.ZERO)
                func load_game() -> Dictionary:
                	if not FileAccess.file_exists(SAVE_PATH):
                		return {}
                	var file := FileAccess.open(SAVE_PATH, FileAccess.READ)
                	if file == null:
                		return {}
                	var stored: Variant = file.get_var()   # never get_var(true): that would decode objects (code)
                	if not (stored is Dictionary):
                		return {}
                	var save: Dictionary = stored
                	if save.get("version", 0) != SAVE_VERSION:
                		return {}
                	return save.get("data", {})

                func save_settings(volume_db: float, fullscreen: bool) -> Error:
                	var config := ConfigFile.new()
                	config.set_value("audio", "volume_db", volume_db)
                	config.set_value("video", "fullscreen", fullscreen)
                	return config.save(SETTINGS_PATH)

                func load_settings() -> ConfigFile:
                	var config := ConfigFile.new()
                	config.load(SETTINGS_PATH)   # a missing file leaves it empty; get_value then returns the default
                	return config

                ## Example: what a player save holds, and reading it back with types.
                func save_player(player: Node2D, coins: int, inventory: Array[String]) -> Error:
                	return save_game({
                		"position": player.global_position,
                		"coins": coins,
                		"inventory": inventory,
                		"level": get_tree().current_scene.scene_file_path if get_tree().current_scene else "",
                	})

                func restore_player(player: Node2D) -> int:
                	var data := load_game()
                	player.global_position = data.get("position", player.global_position)
                	var coins: int = data.get("coins", 0)
                	return coins
                """,
            ["movement_check.gd"] = """
                extends SceneTree
                ## Checks that a player moves the way the keys say, from the CAMERA's point of view.
                ## Run it with Godot itself (headless, no window):
                ##   godot --headless --path <project> --script <this file> -- res://player.tscn [mode] [actions]
                ## mode: auto (default) | 3d | fps (the body turns) | tps (a camera pivot turns) | topdown2d | platformer2d
                ## actions: four Input Map names, forward,back,left,right (3D) or up,down,left,right (2D).
                ##   Defaults: move_forward,move_back,move_left,move_right / move_up,move_down,move_left,move_right
                ## A .gd file works too: it is attached to a default body (3D: CameraPivot > SpringArm3D > Camera3D, Model; 2D: Sprite2D).
                ## Prints one line per check, then "RESULT {json}". Exit code 0 = every check passed.

                const PRESS_FRAMES := 30
                const SETTLE_FRAMES := 8
                const YAWS := [0.0, 90.0, 180.0, -45.0]

                var target := ""
                var mode := "auto"
                var actions: Array = []
                var body: Node = null
                var camera: Camera3D = null
                var yaw_node: Node3D = null
                var checks: Array = []
                var queue: Array = []
                var cur: Dictionary = {}
                var frame := 0
                var start_pos = null
                var expect = null
                var min_y := 0.0
                var spawn = null
                var failed_setup := ""

                func _initialize() -> void:
                	var args := OS.get_cmdline_user_args()
                	if args.is_empty():
                		_abort("usage: --script movement_check.gd -- res://player.tscn [auto|3d|fps|tps|topdown2d|platformer2d] [a,b,c,d]")
                		return
                	target = args[0]
                	if args.size() > 1: mode = args[1]
                	if args.size() > 2: actions = Array(args[2].split(","))
                	if not ResourceLoader.exists(target):
                		_abort("can't find %s in this project (use a res:// path)" % target)
                		return
                	body = _instance(target)
                	if body == null:
                		return
                	var is3d := body is CharacterBody3D or body is RigidBody3D or body is Node3D
                	if mode == "auto":
                		mode = "3d" if is3d else "2d?"
                	var three := mode in ["3d", "fps", "tps"]
                	if actions.is_empty():
                		actions = ["move_forward", "move_back", "move_left", "move_right"] if three else ["move_up", "move_down", "move_left", "move_right"]
                	if actions.size() != 4:
                		_abort("actions must be four names: forward/up, back/down, left, right")
                		return
                	var keys := [KEY_W, KEY_S, KEY_A, KEY_D]
                	for i in 4:
                		_ensure_action(actions[i], keys[i])
                	_ensure_action("jump", KEY_SPACE)
                	if three:
                		_setup_3d()
                	else:
                		_setup_2d()

                func _instance(path: String) -> Node:
                	var res = load(path)
                	if res == null:
                		_abort("couldn't load %s (parse error? run with --check-only first)" % path)
                		return null
                	if res is PackedScene:
                		var n: Node = res.instantiate()
                		if n == null:
                			_abort("couldn't instantiate %s" % path)
                		return n
                	if res is GDScript:
                		if not res.can_instantiate():
                			_abort("%s doesn't compile (parse error). Check it with: godot --headless --path <project> --check-only --script %s" % [path, path])
                			return null
                		var base: String = res.get_instance_base_type()
                		var n: Node
                		var is3d := base in ["CharacterBody3D", "Node3D", "RigidBody3D"]
                		if is3d:
                			n = CharacterBody3D.new() if base == "CharacterBody3D" else Node3D.new()
                			var cs := CollisionShape3D.new(); cs.shape = CapsuleShape3D.new(); cs.name = "CollisionShape3D"; n.add_child(cs)
                		elif base in ["CharacterBody2D", "Node2D", "RigidBody2D"]:
                			n = CharacterBody2D.new() if base == "CharacterBody2D" else Node2D.new()
                			var cs2 := CollisionShape2D.new(); var r := RectangleShape2D.new(); r.size = Vector2(16, 16); cs2.shape = r; cs2.name = "CollisionShape2D"; n.add_child(cs2)
                		else:
                			_abort("%s extends %s; expected CharacterBody3D or CharacterBody2D" % [path, base])
                			return null
                		_build_rig(n, res.source_code, is3d)
                		n.set_script(res)
                		return n
                	_abort("%s is neither a scene nor a script" % path)
                	return null

                ## For a bare .gd: build the child nodes the script refers to ($Head/Camera3D, get_node("Pivot")),
                ## with a guessed type per name, and make sure there is a camera to be relative to.
                func _build_rig(n: Node, src: String, is3d: bool) -> void:
                	var paths: Array = []
                	var re := RegEx.new()
                	re.compile("\\$\"?([A-Za-z0-9_/]+)\"?|get_node(?:_or_null)?\\(\"([A-Za-z0-9_/]+)\"\\)")
                	for m in re.search_all(src):
                		var p: String = m.get_string(1) if m.get_string(1) != "" else m.get_string(2)
                		if p != "" and not p.begins_with("/") and not paths.has(p):
                			paths.append(p)
                	var has_camera := false
                	for p in paths:
                		var parent: Node = n
                		var parts: PackedStringArray = p.split("/")
                		for j in parts.size():
                			var part: String = parts[j]
                			var existing := parent.get_node_or_null(part)
                			if existing == null:
                				existing = _guess_node(part, is3d)
                				existing.name = part
                				parent.add_child(existing)
                			if existing is Camera3D or existing is Camera2D: has_camera = true
                			parent = existing
                	if is3d and not has_camera:
                		# Put the camera under a head/pivot the script mentions, else on a default third-person pivot.
                		var holder: Node = null
                		for name in ["Head", "Neck", "CameraPivot", "Pivot", "CameraRig", "Gimbal", "SpringArm3D", "Twist", "Pitch"]:
                			var found := n.find_child(name, true, false)
                			if found is Node3D: holder = found; break
                		if holder == null:
                			holder = Node3D.new(); holder.name = "CameraPivot"; n.add_child(holder)
                		var cam := Camera3D.new(); cam.name = "Camera3D"; holder.add_child(cam)
                		print("NOTE built a default rig for the bare script: camera under '%s' (pass a .tscn to test your real scene)" % holder.name)
                	if is3d and n.find_child("Model", true, false) == null and n.find_child("Mesh", true, false) == null:
                		var model := Node3D.new(); model.name = "Model"; n.add_child(model)
                	if not is3d and n.find_child("Sprite2D", true, false) == null:
                		var spr := Sprite2D.new(); spr.name = "Sprite2D"; n.add_child(spr)

                func _guess_node(name: String, is3d: bool) -> Node:
                	var l := name.to_lower()
                	if "springarm" in l: return SpringArm3D.new()
                	if l.ends_with("camera") or l.ends_with("camera3d") or l.ends_with("camera2d") or l.ends_with("cam"):
                		return Camera3D.new() if is3d else Camera2D.new()
                	if "animationtree" in l: return AnimationTree.new()
                	if "anim" in l and "sprite" in l: return AnimatedSprite2D.new() if not is3d else AnimatedSprite3D.new()
                	if "animation" in l or l == "anim": return AnimationPlayer.new()
                	if "sprite" in l: return Sprite2D.new() if not is3d else Sprite3D.new()
                	if "ray" in l: return RayCast3D.new() if is3d else RayCast2D.new()
                	if "timer" in l: return Timer.new()
                	if "audio" in l or "sound" in l or "sfx" in l: return AudioStreamPlayer3D.new() if is3d else AudioStreamPlayer2D.new()
                	if "collision" in l: return CollisionShape3D.new() if is3d else CollisionShape2D.new()
                	if "mesh" in l: return MeshInstance3D.new()
                	if "label" in l: return Label.new()
                	return Node3D.new() if is3d else Node2D.new()

                func _ensure_action(action: String, key: Key) -> void:
                	if InputMap.has_action(action):
                		return
                	InputMap.add_action(action)
                	var ev := InputEventKey.new()
                	ev.physical_keycode = key
                	InputMap.action_add_event(action, ev)
                	print("NOTE action '%s' wasn't in the Input Map; added it for this check (bind it in Project Settings > Input Map)" % action)

                func _setup_3d() -> void:
                	var floor := StaticBody3D.new()
                	var cs := CollisionShape3D.new(); var box := BoxShape3D.new(); box.size = Vector3(400, 1, 400); cs.shape = box
                	floor.add_child(cs); floor.position = Vector3(0, -0.5, 0)
                	root.add_child(floor)
                	root.add_child(body)
                	body.position = Vector3(0, 1, 0)   # a direct child of root: the same as global, and safe before the tree runs
                	var cams := body.find_children("*", "Camera3D", true, false)
                	if cams.is_empty():
                		print("NOTE no Camera3D inside the player scene: checking against world axes (Godot forward is -Z)")
                	else:
                		camera = cams[0]
                		# The node that turns the view left/right: the camera's top ancestor below the body, or the body itself.
                		var n: Node = camera
                		while n.get_parent() != body and n.get_parent() != null:
                			n = n.get_parent()
                		yaw_node = n if n != camera and n is Node3D else body
                		if mode == "fps" or (mode != "tps" and String(yaw_node.name).to_lower() in ["head", "neck", "pitch", "eyes"]):
                			yaw_node = body   # first person: the body turns left/right, the head only looks up/down
                		print("NOTE turning the view with %s (mode fps = the body turns, tps = the camera pivot turns)" % ("the body itself" if yaw_node == body else "'%s'" % yaw_node.name))
                	if mode in ["fps", "tps"]:
                		mode = "3d"
                	for yaw in YAWS:
                		for i in 4:
                			queue.append({"yaw": yaw, "i": i})

                func _setup_2d() -> void:
                	var floor := StaticBody2D.new()
                	var cs := CollisionShape2D.new(); var r := RectangleShape2D.new(); r.size = Vector2(8000, 20); cs.shape = r
                	floor.add_child(cs); floor.position = Vector2(0, 120)
                	if mode == "platformer2d" or mode == "2d?":
                		root.add_child(floor)
                	else:
                		floor.free()
                	root.add_child(body)
                	body.position = Vector2(0, 0)
                	if mode == "2d?":
                		queue.append({"detect": true})
                	else:
                		_queue_2d()

                func _queue_2d() -> void:
                	if mode == "topdown2d":
                		for i in 4:
                			queue.append({"i": i})
                	else:
                		queue.append({"i": 2}); queue.append({"i": 3}); queue.append({"jump": true})

                func _physics_process(_delta: float) -> bool:
                	if failed_setup != "":
                		return true
                	if cur.is_empty():
                		if queue.is_empty():
                			_finish()
                			return true
                		cur = queue.pop_front()
                		frame = 0
                		_begin()
                	frame += 1
                	_step()
                	return false

                func _begin() -> void:
                	for a in actions + ["jump"]:
                		Input.action_release(a)
                	if mode == "3d":
                		if cur.has("yaw"):
                			body.global_position = Vector3(0, 1, 0)
                			if "velocity" in body: body.velocity = Vector3.ZERO
                			if yaw_node == body:
                				body.rotation.y = deg_to_rad(cur.yaw)
                			elif yaw_node != null:
                				yaw_node.rotation.y = deg_to_rad(cur.yaw)
                	else:
                		if spawn == null: spawn = body.global_position
                		body.global_position = spawn
                		if "velocity" in body: body.velocity = Vector2.ZERO

                func _step() -> void:
                	if cur.has("detect"):
                		if frame == 1: start_pos = body.global_position
                		if frame == 40:
                			var drop: float = body.global_position.y - start_pos.y
                			mode = "platformer2d" if drop > 2.0 else "topdown2d"
                			print("NOTE no keys pressed: the body %s, so this is a %s game" % ["fell" if drop > 2.0 else "stayed put", "platformer" if mode == "platformer2d" else "top-down"])
                			spawn = body.global_position
                			_queue_2d()
                			cur = {}
                		return
                	if cur.has("jump"):
                		if frame == SETTLE_FRAMES:
                			start_pos = body.global_position; min_y = start_pos.y
                			Input.action_press("jump")
                		elif frame == SETTLE_FRAMES + 3:
                			Input.action_release("jump")
                		elif frame > SETTLE_FRAMES:
                			min_y = min(min_y, body.global_position.y)
                		if frame == SETTLE_FRAMES + 120:
                			var height: float = start_pos.y - min_y
                			var landed: bool = body.is_on_floor() if body.has_method("is_on_floor") else true
                			_add("jump", height > 4.0 and landed, "rose %.1f px (up is -Y in 2D), back on the floor: %s" % [height, landed])
                			cur = {}
                		return
                	if frame == SETTLE_FRAMES:
                		start_pos = body.global_position
                		expect = _expected(cur.i)
                		Input.action_press(actions[cur.i])
                	elif frame == SETTLE_FRAMES + PRESS_FRAMES:
                		Input.action_release(actions[cur.i])
                		var moved = body.global_position - start_pos
                		var label: String = actions[cur.i]
                		if mode == "3d":
                			label = "%s @ camera yaw %d°" % [label, int(cur.yaw)]
                			var flat := Vector3(moved.x, 0, moved.z)
                			if flat.length() < 0.05:
                				_add(label, false, "didn't move")
                			else:
                				var d: float = flat.normalized().dot(expect)
                				var ok: bool = d >= 0.95 and absf(moved.y) < 0.1
                				_add(label, ok, "went %s, wanted %s (match %.2f%s)%s" % [_v3(flat.normalized()), _v3(expect), d, "" if absf(moved.y) < 0.1 else ", drifted %.2f in Y" % moved.y, _facing(flat)])
                		else:
                			var m2: Vector2 = moved
                			if mode == "platformer2d": m2.y = 0.0
                			if m2.length() < 0.5:
                				_add(label, false, "didn't move")
                			else:
                				var d2: float = m2.normalized().dot(expect)
                				_add(label, d2 >= 0.95, "went %s, wanted %s (2D: +Y is DOWN) (match %.2f)" % [_v2(m2.normalized()), _v2(expect), d2])
                		cur = {}

                func _expected(i: int):
                	if mode == "3d":
                		var f := Vector3(0, 0, -1)
                		var r := Vector3(1, 0, 0)
                		if camera != null:
                			var b := camera.global_transform.basis
                			f = Vector3(-b.z.x, 0, -b.z.z).normalized()
                			r = Vector3(b.x.x, 0, b.x.z).normalized()
                		return [f, -f, -r, r][i]
                	return [Vector2(0, -1), Vector2(0, 1), Vector2(-1, 0), Vector2(1, 0)][i]

                func _visual() -> Node3D:
                	for name in ["Model", "Mesh", "Skin", "Visual", "Visuals", "Armature", "Character"]:
                		var n := body.find_child(name, true, false)
                		if n is Node3D: return n
                	return null

                ## Info only (not a pass/fail): does the visual child face the way it moved, with its -Z?
                func _facing(flat: Vector3) -> String:
                	if yaw_node == body:
                		return ""
                	var vis := _visual()
                	if vis == null:
                		return ""
                	var face := -vis.global_transform.basis.z
                	face.y = 0
                	var d := face.normalized().dot(flat.normalized())
                	return "; '%s' faces the movement: %s (%.2f)" % [vis.name, "yes" if d > 0.9 else "no — rotate it so its -Z points along the velocity", d]

                func _add(name: String, ok: bool, detail: String) -> void:
                	checks.append({"name": name, "ok": ok, "detail": detail})
                	print("%s %s: %s" % ["PASS" if ok else "FAIL", name, detail])

                func _v3(v: Vector3) -> String:
                	return "(%.2f, %.2f, %.2f)" % [v.x, v.y, v.z]

                func _v2(v: Vector2) -> String:
                	return "(%.2f, %.2f)" % [v.x, v.y]

                func _abort(msg: String) -> void:
                	failed_setup = msg
                	print("RESULT " + JSON.stringify({"ok": false, "error": msg, "checks": []}))
                	quit(2)

                func _finish() -> void:
                	var ok := not checks.is_empty()
                	for c in checks:
                		ok = ok and c.ok
                	print("RESULT " + JSON.stringify({"ok": ok, "mode": mode, "target": target, "checks": checks}))
                	quit(0 if ok else 1)
                """,
            ["framerate_check.gd"] = """
                extends SceneTree
                ## Checks that a player moves the same at 30, 60 and 144 physics ticks per second.
                ## Code that forgets delta (velocity.x += 20), smooths with a constant lerp weight
                ## (lerp(v, target, 0.1)) or counts frames instead of seconds moves a different distance
                ## at each rate, so the game plays differently on a faster or slower machine.
                ## Run it with Godot itself (headless, no window):
                ##   godot --headless --path <project> --script <this file> -- res://player.tscn [action] [seconds]
                ## action: the Input Map action held down. Default move_right (2D) or move_forward (3D).
                ##   An action with "jump" in its name measures the jump height instead of the distance.
                ## seconds: how long it's held (default 1.0), the same simulated time at every rate.
                ## A .gd file works too: it is attached to a default body with the child nodes it names.
                ## Prints one line per rate, PASS/FAIL, then "RESULT {json}". Exit 0 = within 5% at every rate
                ## (10% for a jump's height).

                const RATES := [30, 60, 144]
                const SETTLE_SECONDS := 1.0
                const TOLERANCE := 0.05
                const JUMP_TOLERANCE := 0.1   # a jump's peak is a few % higher at 30 Hz even in correct code (Euler steps)

                var target := ""
                var action := ""
                var seconds := 1.0
                var is3d := false
                var runs: Array = []

                func _initialize() -> void:
                	var args := OS.get_cmdline_user_args()
                	if args.is_empty():
                		_finish_error("usage: --script framerate_check.gd -- res://player.tscn [action] [seconds]")
                		return
                	target = args[0]
                	if args.size() > 1: action = args[1]
                	if args.size() > 2: seconds = maxf(args[2].to_float(), 0.1)
                	if not ResourceLoader.exists(target):
                		_finish_error("can't find %s in this project (use a res:// path)" % target)
                		return
                	_run()

                func _run() -> void:
                	await physics_frame
                	var probe := _instance()
                	if probe == null:
                		return
                	is3d = probe is Node3D
                	probe.free()
                	if action == "":
                		action = "move_forward" if is3d else "move_right"
                	for a: String in ["move_forward", "move_back", "move_left", "move_right", "move_up", "move_down", "jump", action]:
                		_ensure_action(a)
                	var original: int = Engine.physics_ticks_per_second
                	for rate: int in RATES:
                		var run: Dictionary = await _measure(rate)
                		if run.is_empty():
                			return
                		runs.append(run)
                	Engine.physics_ticks_per_second = original
                	_finish()

                ## One run: a fresh player on a floor, settled for SETTLE_SECONDS, then the action held for `seconds`.
                func _measure(rate: int) -> Dictionary:
                	Engine.physics_ticks_per_second = rate
                	# Steps already queued in this frame keep the old delta: wait until the new one is in use.
                	await process_frame
                	var delta := 0.0
                	for i in 30:
                		await physics_frame
                		delta = root.get_physics_process_delta_time()
                		if absf(delta - 1.0 / rate) < 0.0001:
                			break
                	var world: Node = Node3D.new() if is3d else Node2D.new()
                	root.add_child(world)
                	_add_floor(world)
                	var body := _instance()
                	if body == null:
                		return {}
                	world.add_child(body)
                	if is3d:
                		body.global_position = Vector3(0, 1, 0)
                	else:
                		body.global_position = Vector2(0, 0)
                	for a: StringName in InputMap.get_actions():
                		Input.action_release(a)
                	for i: int in int(round(SETTLE_SECONDS * rate)):
                		await physics_frame
                	var start: Variant = body.global_position
                	var peak := 0.0
                	var steps := int(round(seconds * rate))
                	Input.action_press(action)
                	for i in steps:
                		await physics_frame
                		peak = maxf(peak, _rise(start, body.global_position))
                	Input.action_release(action)
                	var moved: Variant = body.global_position - start
                	var amount := peak if "jump" in action else _distance(moved)
                	var unit := "m" if is3d else "px"
                	print("%d Hz (physics delta %.5f s): %s %.3f %s in %d steps = %.2f s" % [rate, delta, "rose" if "jump" in action else "moved", amount, unit, steps, steps * delta])
                	root.remove_child(world)
                	world.free()
                	return {"rate": rate, "delta": delta, "steps": steps, "amount": amount}

                func _distance(moved: Variant) -> float:
                	if moved is Vector3:
                		var m3: Vector3 = moved
                		return Vector2(m3.x, m3.z).length()   # along the ground
                	var m2: Vector2 = moved
                	return m2.length()

                func _rise(start: Variant, now: Variant) -> float:
                	if now is Vector3:
                		return (now as Vector3).y - (start as Vector3).y
                	return (start as Vector2).y - (now as Vector2).y   # 2D: up is -Y

                func _add_floor(world: Node) -> void:
                	if is3d:
                		var floor3 := StaticBody3D.new()
                		var cs3 := CollisionShape3D.new(); var box := BoxShape3D.new(); box.size = Vector3(4000, 1, 4000); cs3.shape = box
                		floor3.add_child(cs3); floor3.position = Vector3(0, -0.5, 0)
                		world.add_child(floor3)
                	else:
                		var floor2 := StaticBody2D.new()
                		var cs2 := CollisionShape2D.new(); var rect := RectangleShape2D.new(); rect.size = Vector2(100000, 20); cs2.shape = rect
                		floor2.add_child(cs2); floor2.position = Vector2(0, 120)
                		world.add_child(floor2)

                func _instance() -> Node:
                	var res: Resource = load(target)
                	if res == null:
                		_finish_error("couldn't load %s (parse error? run it with --check-only first)" % target)
                		return null
                	if res is PackedScene:
                		return (res as PackedScene).instantiate()
                	if not (res is GDScript):
                		_finish_error("%s is neither a scene nor a script" % target)
                		return null
                	if not (res as GDScript).can_instantiate():
                		_finish_error("%s doesn't compile (parse error). Check it with: godot --headless --path <project> --check-only --script %s" % [target, target])
                		return null
                	var script := res as GDScript
                	var base: String = script.get_instance_base_type()
                	var n: Node
                	if base in ["CharacterBody3D", "RigidBody3D", "Node3D"]:
                		n = CharacterBody3D.new() if base == "CharacterBody3D" else Node3D.new()
                		var cs3 := CollisionShape3D.new(); cs3.shape = CapsuleShape3D.new(); cs3.name = "CollisionShape3D"; n.add_child(cs3)
                	elif base in ["CharacterBody2D", "RigidBody2D", "Node2D"]:
                		n = CharacterBody2D.new() if base == "CharacterBody2D" else Node2D.new()
                		var cs2 := CollisionShape2D.new(); var rect := RectangleShape2D.new(); rect.size = Vector2(16, 16)
                		cs2.shape = rect; cs2.name = "CollisionShape2D"; n.add_child(cs2)
                	else:
                		_finish_error("%s extends %s; expected CharacterBody3D or CharacterBody2D" % [target, base])
                		return null
                	_build_children(n, script.source_code, n is Node3D)
                	n.set_script(script)
                	return n

                ## For a bare .gd: create the child nodes it refers to ($Head/Camera3D, get_node("Pivot")).
                func _build_children(n: Node, src: String, three: bool) -> void:
                	var re := RegEx.new()
                	re.compile("\\$\"?([A-Za-z0-9_/]+)\"?|get_node(?:_or_null)?\\(\"([A-Za-z0-9_/]+)\"\\)")
                	for m: RegExMatch in re.search_all(src):
                		var p: String = m.get_string(1) if m.get_string(1) != "" else m.get_string(2)
                		if p == "" or p.begins_with("/"):
                			continue
                		var parent: Node = n
                		for part: String in p.split("/"):
                			var existing := parent.get_node_or_null(NodePath(part))
                			if existing == null:
                				existing = _guess_node(part, three)
                				existing.name = part
                				parent.add_child(existing)
                			parent = existing

                func _guess_node(name: String, three: bool) -> Node:
                	var l := name.to_lower()
                	if "springarm" in l: return SpringArm3D.new()
                	if l.ends_with("camera") or l.ends_with("camera3d") or l.ends_with("camera2d") or l.ends_with("cam"):
                		return Camera3D.new() if three else Camera2D.new()
                	if "anim" in l and "sprite" in l: return AnimatedSprite3D.new() if three else AnimatedSprite2D.new()
                	if "animation" in l or l == "anim": return AnimationPlayer.new()
                	if "sprite" in l: return Sprite3D.new() if three else Sprite2D.new()
                	if "ray" in l: return RayCast3D.new() if three else RayCast2D.new()
                	if "timer" in l: return Timer.new()
                	if "label" in l: return Label.new()
                	return Node3D.new() if three else Node2D.new()

                func _ensure_action(a: String) -> void:
                	if InputMap.has_action(a):
                		return
                	InputMap.add_action(a)
                	if a == action:
                		print("NOTE action '%s' wasn't in the Input Map; added it for this check" % a)

                func _finish() -> void:
                	var lo := INF
                	var hi := 0.0
                	var rates_ok := true
                	for r: Dictionary in runs:
                		lo = minf(lo, r["amount"])
                		hi = maxf(hi, r["amount"])
                		rates_ok = rates_ok and absf(float(r["delta"]) - 1.0 / float(r["rate"])) < 0.0001
                	var spread := (hi - lo) / hi if hi > 0.0 else 0.0
                	var moved := hi > 0.001
                	var allowed := JUMP_TOLERANCE if "jump" in action else TOLERANCE
                	var ok := moved and rates_ok and spread <= allowed
                	var names := PackedStringArray()
                	for r: int in RATES:
                		names.append(str(r))
                	var detail := "spread %.1f%% across %s Hz (allowed %d%%)" % [spread * 100.0, "/".join(names), int(allowed * 100.0)]
                	if not moved:
                		detail = "the player didn't move while '%s' was held (is that the right action?)" % action
                	elif not rates_ok:
                		detail = "the physics rate didn't change (Engine.physics_ticks_per_second is locked?)"
                	elif not ok:
                		detail += ": something is per frame, not per second. Multiply rates by delta, use lerp weight 1.0 - exp(-k * delta), count seconds not frames"
                	print("%s same %s at every physics rate: %s" % ["PASS" if ok else "FAIL", "jump height" if "jump" in action else "distance", detail])
                	print("RESULT " + JSON.stringify({"ok": ok, "target": target, "action": action, "seconds": seconds, "spread": spread, "runs": runs}))
                	quit(0 if ok else 1)

                func _finish_error(msg: String) -> void:
                	print("RESULT " + JSON.stringify({"ok": false, "error": msg, "runs": []}))
                	quit(2)
                """,
            ["godot3-to-4.md"] = """
                # Godot 3 → Godot 4: what changed

                Every Godot 4 form on the right was checked against Godot 4.8 (`--check-only`).
                For a whole project, Godot's own converter exists (`--convert-3to4`). Its output
                still needs review.

                ## GDScript syntax

                | Godot 3 | Godot 4 |
                |---|---|
                | `onready var x = $X` | `@onready var x: Node = $X` |
                | `export var speed = 5.0` | `@export var speed := 5.0` |
                | `export(int, 0, 10) var n` | `@export_range(0, 10) var n: int` |
                | `tool` (top of file) | `@tool` |
                | `yield(get_tree().create_timer(1), "timeout")` | `await get_tree().create_timer(1.0).timeout` |
                | `yield(obj, "done")` | `await obj.done` |
                | `connect("pressed", self, "_on_pressed")` | `pressed.connect(_on_pressed)` |
                | `emit_signal("hit", 2)` | `hit.emit(2)` |
                | `var hp setget set_hp, get_hp` | `var hp: int:` + indented `set(value):` / `get:` blocks, or `var hp: int: set = set_hp, get = get_hp` |
                | `funcref(obj, "m")` | `obj.m` (a Callable); `Callable(obj, "m")` |
                | `master` / `puppet` / `remote func` | `@rpc("any_peer") func` |
                | `.empty()` | `.is_empty()` |

                ## Physics bodies and movement

                | Godot 3 | Godot 4 |
                |---|---|
                | `KinematicBody` / `KinematicBody2D` | `CharacterBody3D` / `CharacterBody2D` |
                | `velocity = move_and_slide(velocity, Vector3.UP)` | `velocity = ...` then `move_and_slide()` (no arguments, returns bool) |
                | `move_and_slide_with_snap(...)` | `floor_snap_length` property + `move_and_slide()` |
                | `KinematicCollision` | `KinematicCollision3D` / `KinematicCollision2D` |
                | `RigidBody` / `StaticBody` / `Area` | `RigidBody3D` / `StaticBody3D` / `Area3D` |
                | `CollisionShape` / `RayCast` | `CollisionShape3D` / `RayCast3D` |
                | `get_world()` | `get_world_3d()` |

                ## Nodes renamed

                | Godot 3 | Godot 4 |
                |---|---|
                | `Spatial` | `Node3D` |
                | `translation` (Spatial) | `position` |
                | `MeshInstance` / `Camera` / `Light` | `MeshInstance3D` / `Camera3D` / `Light3D` |
                | `Sprite` | `Sprite2D` |
                | `Position2D` / `Position3D` | `Marker2D` / `Marker3D` |
                | `Particles2D` / `Particles` | `GPUParticles2D` / `GPUParticles3D` |
                | `Light2D` | `PointLight2D` |
                | `YSort` | any `Node2D` with `y_sort_enabled = true` |
                | `TileMap` | `TileMapLayer` (one node per layer; `TileMap` is deprecated) |
                | `VisibilityNotifier` | `VisibleOnScreenNotifier3D` / `...2D` |
                | `Tween` node | `var t := create_tween()` then `t.tween_property(node, "position", to, 0.5)` |
                | `ARVROrigin` etc. | `XROrigin3D` etc. |
                | `VisualServer` / `Physics2DServer` | `RenderingServer` / `PhysicsServer2D` |

                ## Functions renamed

                | Godot 3 | Godot 4 |
                |---|---|
                | `instance()` | `instantiate()` |
                | `get_tree().change_scene("res://x.tscn")` | `get_tree().change_scene_to_file("res://x.tscn")` |
                | `change_scene_to(packed)` | `change_scene_to_packed(packed)` |
                | `deg2rad` / `rad2deg` | `deg_to_rad` / `rad_to_deg` |
                | `rand_range(a, b)` | `randf_range(a, b)` (and `randi_range`) |
                | `stepify(x, s)` | `snapped(x, s)` |
                | `linear_interpolate` | `lerp` |
                | `OS.get_ticks_msec()` | `Time.get_ticks_msec()` |
                | `File.new().open(p, File.READ)` | `FileAccess.open(p, FileAccess.READ)` |
                | `Directory` | `DirAccess` |
                | `to_json(v)` / `parse_json(s)` | `JSON.stringify(v)` / `JSON.parse_string(s)` |
                | `str2var` / `var2str` | `str_to_var` / `var_to_str` |
                | `Engine.editor_hint` | `Engine.is_editor_hint()` |
                | `xform(v)` / `xform_inv(v)` | `transform * v` / `v * transform` (orthonormal only) |

                ## Types and constants

                | Godot 3 | Godot 4 |
                |---|---|
                | `Transform` / `Quat` | `Transform3D` / `Quaternion` |
                | `PoolStringArray` (all `Pool*Array`) | `PackedStringArray` (`Packed*Array`) |
                | `BUTTON_LEFT` | `MOUSE_BUTTON_LEFT` |
                | `event.scancode` / `physical_scancode` | `event.keycode` / `physical_keycode` |
                """,
            ["art-and-style.md"] = """
                # Art and style in Godot 4

                Every setting name and property here was checked against Godot 4.8.

                ## Decide the look first, then set it once

                Ask the user, or infer from their assets, which of these the game is: pixel art
                2D, hi-res 2D, low-poly or stylized 3D, or realistic 3D. Then set the project up
                for that look before writing scenes. Mixed settings, such as smoothed pixel art or
                a sky-lit 3D scene with no environment, are what make a game look "off".

                ## Pixel-art 2D

                - Pick a low base resolution and keep it: e.g. 320×180, 384×216 or 640×360
                  (16:9). Project Settings:
                  - `display/window/size/viewport_width` / `viewport_height`: the base resolution.
                  - `display/window/size/window_width_override` / `window_height_override`: a
                    bigger window for desktop (e.g. 1280×720). This is optional.
                  - `display/window/stretch/mode = "viewport"`: renders at the base resolution and
                    scales up, so the pixels stay crisp. Use `"canvas_items"` for hi-res 2D or
                    UI-heavy games.
                  - `display/window/stretch/scale_mode = "integer"`: whole-number scaling only,
                    so there are no uneven pixels. The default is `"fractional"`.
                  - `display/window/stretch/aspect = "keep"` (the default) letterboxes.
                - `rendering/textures/canvas_textures/default_texture_filter = Nearest` (the
                  default is Linear, which blurs pixel art). In Godot 4 the filter is a
                  CanvasItem setting (`texture_filter`), not an import option.
                - `rendering/2d/snap/snap_2d_transforms_to_pixel = true` stops sprites
                  shimmering between pixels (and `snap_2d_vertices_to_pixel` for polygons).
                - Keep one pixel density: all sprites at the same pixels-per-tile (16 or 32).
                  Don't scale sprites by non-integers.
                - Camera2D: `zoom` in whole numbers, and `position_smoothing_enabled = true` for
                  smooth follow.
                - Depth sorting: put characters and props under a `Node2D` with
                  `y_sort_enabled = true`, with each sprite's origin at its feet.
                - Levels: `TileMapLayer` (one node per layer), with a TileSet whose tile size matches
                  the art.

                ## Hi-res 2D

                - `stretch/mode = "canvas_items"`, `aspect = "expand"` for different screen
                  shapes. Keep the Linear filter and turn on mipmaps only if you zoom out a lot.
                - Light: `PointLight2D` / `DirectionalLight2D` plus `LightOccluder2D`, with
                  normal maps through `CanvasTexture`.

                ## 3D: the environment is half the look

                - **The editor's preview sun and sky are NOT in the game.** If the running game
                  looks flat or grey while the editor looked fine, the scene has no
                  `WorldEnvironment` / `DirectionalLight3D`. Add both to the main scene (the
                  editor's "Add Sun to Scene" / "Add Environment to Scene" buttons do it).
                - `WorldEnvironment.environment`, an `Environment`, with:
                  - `background_mode = BG_SKY`, with a `Sky` whose `sky_material` is a
                    `ProceduralSkyMaterial` (stylized) or `PhysicalSkyMaterial` (realistic).
                  - `ambient_light_source = AMBIENT_SOURCE_SKY`.
                  - `tonemap_mode`: `TONE_MAPPER_AGX` or `TONE_MAPPER_FILMIC` for natural
                    contrast, `TONE_MAPPER_ACES` for punchier colour, and `LINEAR` only for flat
                    and unlit styles.
                  - `glow_enabled` (soft bloom on bright things), `ssao_enabled` (contact
                    shadows), `ssil_enabled`, `sdfgi_enabled` (real-time bounce light, larger
                    scenes), and `fog_enabled` / `volumetric_fog_enabled` for depth and mood.
                - `DirectionalLight3D` with `shadow_enabled = true`, angled about 30–60° down, not
                  straight overhead.
                - Renderer (`rendering/renderer/rendering_method`): `forward_plus` (desktop,
                  every effect), `mobile`, or `gl_compatibility` (web and old GPUs: no SDFGI,
                  SSAO, SSIL or volumetric fog, so don't rely on them there).
                - Scale: 1 unit = 1 metre. A person is about 1.8 tall, a door about 2.1. Wrong scale
                  breaks lighting, physics and camera feel.

                ## 3D materials and styles

                - `StandardMaterial3D`: `albedo_color` / `albedo_texture`, `roughness` (most
                  things 0.6–0.9), `metallic` (0 unless it is bare metal), and a normal map for
                  detail.
                - Toon look, with no shader needed: `diffuse_mode = DIFFUSE_TOON`,
                  `specular_mode = SPECULAR_TOON`. Add an outline with a second material pass
                  (`next_pass`) using cull-front and grow, or a custom spatial shader.
                - Flat or unlit look: `shading_mode = SHADING_MODE_UNSHADED`.
                - Pixel-art textures on 3D models: `texture_filter = TEXTURE_FILTER_NEAREST` on
                  the material.
                - Low-poly: a small, consistent palette (one palette texture shared across
                  models), flat-shaded normals exported from the modelling tool, and the
                  environment doing the mood.
                - Custom shaders: `shader_type spatial;` (3D) or `shader_type canvas_item;`
                  (2D), applied through a `ShaderMaterial`.

                ## Consistency checklist (before you say the look is done)

                - One art direction: palette, outline or no outline, filter, and pixel density.
                - Lighting exists in the running game, not only in the editor.
                - Camera framing fits the genre: third-person camera behind and above the
                  shoulder (SpringArm3D so it doesn't clip walls), top-down 2D centred, and
                  side view with look-ahead in the movement direction.
                - Take a screenshot of the RUNNING game (see `godot-debugging`) and describe it
                  back before claiming a visual change worked.
                """,
            ["godot-habits.md"] = """
                # Godot 4 habits: wrong code, right code, why

                Each habit shows code that models write, the fix, and the reason. Every snippet
                was parse-checked on Godot 4.8 (`--check-only`), and the numbers were measured
                headless on Godot 4.8. Prove your own code with the bundled `framerate_check.gd`
                (the same distance at 30, 60 and 144 physics ticks) and `movement_check.gd`.

                ## Frame-rate independence

                ### 1. Rates are per second, times delta

                Wrong:
                ```gdscript
                extends Node2D

                func _process(_delta: float) -> void:
                	position.x += 5   # 5 px per FRAME: 300 px/s at 60 FPS, 720 px/s at 144 FPS
                ```
                Right:
                ```gdscript
                extends Node2D

                const SPEED := 300.0   # px per SECOND

                func _process(delta: float) -> void:
                	position.x += SPEED * delta
                ```
                Why: frames come at different rates on different machines (and the same machine
                under load). Speeds, accelerations and turn rates are per second; multiply them
                by `delta` (seconds since the last call). A jump is an instant change of
                velocity, so `velocity.y = JUMP_VELOCITY` takes no delta.

                ### 2. Acceleration and friction: move_toward with rate * delta

                Wrong:
                ```gdscript
                extends CharacterBody2D

                const MAX_SPEED := 220.0

                func _physics_process(_delta: float) -> void:
                	if Input.is_action_pressed("move_right"):
                		velocity.x += 20          # per frame
                	else:
                		velocity.x *= 0.8         # per frame
                	velocity.x = clampf(velocity.x, -MAX_SPEED, MAX_SPEED)
                	move_and_slide()
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                const MAX_SPEED := 220.0      # px/s
                const ACCELERATION := 1800.0  # px/s²: full speed in about 0.12 s
                const FRICTION := 2400.0      # px/s²

                func _physics_process(delta: float) -> void:
                	var axis := Input.get_axis("move_left", "move_right")
                	var rate := ACCELERATION if axis != 0.0 else FRICTION
                	velocity.x = move_toward(velocity.x, axis * MAX_SPEED, rate * delta)
                	move_and_slide()
                ```
                Why: measured with `framerate_check.gd`, the wrong version moved 183, 202 and
                212 px in one second at 30, 60 and 144 Hz (14% apart); the right one moves
                the same distance at every rate. For a decay (drag), use `velocity *= exp(-drag * delta)`
                instead of `velocity *= 0.9`.

                ### 3. Smoothing: lerp weight 1.0 - exp(-k * delta)

                Wrong:
                ```gdscript
                extends Camera3D

                @export var target: Node3D

                func _physics_process(_delta: float) -> void:
                	global_position = global_position.lerp(target.global_position + Vector3(0, 4, 7), 0.1)
                ```
                Right:
                ```gdscript
                extends Camera3D

                @export var target: Node3D
                @export var smoothing := 5.0   # 1/s: 63% of the gap closes in 1/smoothing seconds

                func _physics_process(delta: float) -> void:
                	var goal := target.global_position + Vector3(0, 4, 7)
                	global_position = global_position.lerp(goal, 1.0 - exp(-smoothing * delta))
                ```
                Why: a constant weight closes 10% of the gap per FRAME, so the camera is faster
                at a higher frame rate. Measured over 0.5 s: 7.94 m at 30 Hz, 9.58 m at 60 Hz,
                9.99 m at 144 Hz (21% apart) for the wrong one; 9.18 m at all three for the
                right one. The same rule applies to `lerp_angle`, `slerp`, `Color.lerp` and to
                a constant-weight `lerp(velocity.x, target, 0.1)`.

                ### 4. move_and_slide() already uses delta

                Wrong:
                ```gdscript
                extends CharacterBody3D

                const SPEED := 5.0

                func _physics_process(delta: float) -> void:
                	var input := Input.get_vector("move_left", "move_right", "move_forward", "move_back")
                	velocity = Vector3(input.x, 0.0, input.y) * SPEED * delta   # tiny, and frame-rate dependent
                	move_and_slide()
                ```
                Right:
                ```gdscript
                extends CharacterBody3D

                const SPEED := 5.0   # m/s

                func _physics_process(_delta: float) -> void:
                	var input := Input.get_vector("move_left", "move_right", "move_forward", "move_back")
                	velocity = Vector3(input.x, 0.0, input.y) * SPEED
                	move_and_slide()
                ```
                Why: `velocity` is in units per second and `move_and_slide()` multiplies by the
                physics delta itself. Multiplying again made a 5 m/s player crawl 0.17, 0.08
                and 0.03 m in one second at 30, 60 and 144 Hz (the right one: 5 m at each). `move_and_collide(velocity * delta)` is the
                one that needs delta, because it takes a motion, not a velocity.

                ### 5. Count seconds, not frames

                Wrong:
                ```gdscript
                extends CharacterBody2D

                var frames_in_air := 0

                func _physics_process(_delta: float) -> void:
                	frames_in_air = 0 if is_on_floor() else frames_in_air + 1
                	if Input.is_action_just_pressed("jump") and frames_in_air < 6:   # 0.2 s at 30 Hz, 0.04 s at 144 Hz
                		velocity.y = -420.0
                	move_and_slide()
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                const COYOTE_TIME := 0.1   # s
                var time_in_air := 0.0

                func _physics_process(delta: float) -> void:
                	time_in_air = 0.0 if is_on_floor() else time_in_air + delta
                	if Input.is_action_just_pressed("jump") and time_in_air < COYOTE_TIME:
                		velocity.y = -420.0
                	move_and_slide()
                ```
                Why: the physics rate is a project setting (`Engine.physics_ticks_per_second`,
                60 by default) and games raise it to 120 or 144. Timers, cooldowns, coyote
                time, invincibility and animation holds are all in seconds.

                ### 6. The right callback for the job

                Wrong:
                ```gdscript
                extends CharacterBody3D

                const MOUSE_SENSITIVITY := 0.003

                func _process(delta: float) -> void:
                	velocity.x = Input.get_axis("move_left", "move_right") * 5.0
                	move_and_slide()   # a physics body moved from the render loop

                func _input(event: InputEvent) -> void:
                	if event is InputEventMouseMotion:
                		rotate_y(-event.relative.x * MOUSE_SENSITIVITY * get_process_delta_time())   # mouse x delta: wrong
                ```
                Right:
                ```gdscript
                extends CharacterBody3D

                const MOUSE_SENSITIVITY := 0.003   # radians per pixel of mouse motion

                func _physics_process(_delta: float) -> void:
                	velocity.x = Input.get_axis("move_left", "move_right") * 5.0
                	move_and_slide()

                func _unhandled_input(event: InputEvent) -> void:
                	if event is InputEventMouseMotion:
                		rotate_y(-event.relative.x * MOUSE_SENSITIVITY)
                ```
                Why: bodies move in `_physics_process` (fixed steps, in sync with collisions);
                visuals that aren't bodies can use `_process`. Mouse motion is already a
                distance (pixels since the last event), so multiplying it by delta makes the
                look speed depend on the frame rate. A gamepad stick IS a rate: stick look uses
                `stick * TURN_SPEED * delta`. Use `_unhandled_input` so UI clicks don't turn the camera.

                ## Game feel (platformers)

                ### 7. Coyote time, jump buffer, variable jump, faster fall

                Wrong:
                ```gdscript
                extends CharacterBody2D

                var gravity: float = ProjectSettings.get_setting("physics/2d/default_gravity")

                func _physics_process(delta: float) -> void:
                	if not is_on_floor():
                		velocity.y += gravity * delta
                	if Input.is_action_just_pressed("jump") and is_on_floor():
                		velocity.y = -420.0
                	move_and_slide()
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                const JUMP_VELOCITY := -420.0     # px/s; up is -Y in 2D
                const COYOTE_TIME := 0.1          # s: jump still works just after running off a ledge
                const JUMP_BUFFER_TIME := 0.1     # s: a press just before landing still jumps
                const JUMP_CUT := 0.45            # release while rising: keep 45% of the upward speed
                const FALL_GRAVITY_SCALE := 1.7   # fall faster than you rise

                var gravity: float = ProjectSettings.get_setting("physics/2d/default_gravity")
                var coyote_left := 0.0
                var buffer_left := 0.0

                func _physics_process(delta: float) -> void:
                	coyote_left = COYOTE_TIME if is_on_floor() else maxf(coyote_left - delta, 0.0)
                	if Input.is_action_just_pressed("jump"):
                		buffer_left = JUMP_BUFFER_TIME
                	else:
                		buffer_left = maxf(buffer_left - delta, 0.0)
                	if not is_on_floor():
                		var mult := FALL_GRAVITY_SCALE if velocity.y > 0.0 else 1.0
                		velocity.y += gravity * mult * delta
                	if buffer_left > 0.0 and coyote_left > 0.0:
                		velocity.y = JUMP_VELOCITY
                		buffer_left = 0.0
                		coyote_left = 0.0
                	if Input.is_action_just_released("jump") and velocity.y < 0.0:
                		velocity.y *= JUMP_CUT
                	move_and_slide()
                ```
                Why: the wrong version ignores a jump pressed one frame after leaving a ledge
                or a few frames before landing; players feel that as "the controls ate my
                jump". Measured at 60 Hz (this code with horizontal movement added, and
                `platformer2d_feel.gd`): a jump 5 frames after the ledge works and 20 frames
                after doesn't; a press 5 frames before landing jumps on landing and one 20
                frames before is forgotten; a tap peaks at 30.8 px and a held jump at 93.6 px
                (0.33). The wrong version fails the coyote, buffer and tap checks. Typical values: coyote 0.08-0.15 s, buffer
                0.1-0.15 s, fall gravity x1.5-2.5, jump cut 0.4-0.5, full ground speed in about
                0.1 s with less control in the air. `platformer2d_feel.gd` is the full version.

                ## Cameras

                ### 8. Smooth follow

                Wrong: a `Camera3D` child of the player (it follows rigidly, every bump shakes
                the view), or a constant lerp weight (habit 3).

                Right: `follow_camera_3d.gd`: a camera outside the player (or a child with
                `top_level = true`) that moves with `lerp(goal, 1.0 - exp(-k * delta))`. In 2D,
                Camera2D has smoothing built in:
                ```gdscript
                extends Camera2D

                func _ready() -> void:
                	position_smoothing_enabled = true   # Godot 3 called it smoothing_enabled
                	position_smoothing_speed = 6.0
                ```
                Why: the exp weight covers the same distance per second at any rate (habit 3).

                ### 9. SpringArm3D must not hit the player

                Wrong:
                ```gdscript
                extends CharacterBody3D

                @onready var spring_arm: SpringArm3D = $CameraPivot/SpringArm3D

                func _ready() -> void:
                	spring_arm.spring_length = 4.0   # and nothing else: the arm also collides with this body
                ```
                Right:
                ```gdscript
                extends CharacterBody3D

                const PLAYER_LAYER := 2

                @onready var spring_arm: SpringArm3D = $CameraPivot/SpringArm3D

                func _ready() -> void:
                	spring_arm.spring_length = 4.0
                	spring_arm.add_excluded_object(get_rid())
                	# or: put the player on its own layer and leave it out of the arm's mask
                	collision_layer = 1 << (PLAYER_LAYER - 1)
                	spring_arm.set_collision_mask_value(PLAYER_LAYER, false)
                ```
                Why: a SpringArm3D's mask is layer 1 by default, the same as every body. When
                its sweep crosses the player's own capsule (pivot above the head, camera pitched
                up), the camera snaps in: measured 0.32-0.84 m of a 4 m arm; 4.00 m with either fix.

                ### 10. Camera2D limits are pixels

                Wrong:
                ```gdscript
                extends Camera2D

                @export var level: TileMapLayer

                func _ready() -> void:
                	limit_right = level.get_used_rect().end.x   # that's in CELLS: stops after 50 px, not 50 tiles
                ```
                Right:
                ```gdscript
                extends Camera2D

                @export var level: TileMapLayer

                func _ready() -> void:
                	var used: Rect2i = level.get_used_rect()        # cells
                	var cell: Vector2i = level.tile_set.tile_size   # px per cell
                	limit_left = used.position.x * cell.x
                	limit_top = used.position.y * cell.y
                	limit_right = used.end.x * cell.x
                	limit_bottom = used.end.y * cell.y
                ```
                Why: `limit_left/top/right/bottom` are integer pixels in world space (this
                assumes the TileMapLayer sits at the origin with scale 1; otherwise add its
                position and multiply by its scale). `limit_smoothed = true` eases into them.

                ### 11. Screen shake: trauma squared, decaying per second

                Wrong:
                ```gdscript
                extends Camera2D

                var shaking := false

                func _process(_delta: float) -> void:
                	if shaking:
                		offset += Vector2(randf_range(-4.0, 4.0), randf_range(-4.0, 4.0))   # a random walk: drifts away, never returns
                ```
                Right:
                ```gdscript
                extends Camera2D

                @export var decay := 1.6                       # trauma lost per second
                @export var max_offset := Vector2(18.0, 14.0)  # px at trauma 1
                var trauma := 0.0

                func add_trauma(amount: float) -> void:
                	trauma = clampf(trauma + amount, 0.0, 1.0)

                func _process(delta: float) -> void:
                	trauma = maxf(trauma - decay * delta, 0.0)
                	var shake := trauma * trauma
                	offset = max_offset * shake * Vector2(randf_range(-1.0, 1.0), randf_range(-1.0, 1.0))
                ```
                Why: shake = trauma² makes small hits subtle and big ones strong; decaying in
                seconds makes it last the same at any frame rate; and at trauma 0 the offset is
                exactly the rest value. `screen_shake_2d.gd` (smooth noise, optional roll, keeps
                your own rest offset) returned to exactly (0, 0) after 0.63 s from trauma 1.

                ## Physics setup

                ### 12. Slopes and floor snapping

                Wrong:
                ```gdscript
                extends CharacterBody2D

                func _physics_process(_delta: float) -> void:
                	if Input.is_action_just_pressed("jump") and is_on_floor():
                		floor_snap_length = 0.0   # Godot 3 habit (snap = Vector2.ZERO when jumping); never restored
                		velocity.y = -420.0
                	move_and_slide()
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                func _ready() -> void:
                	floor_max_angle = deg_to_rad(50.0)   # steeper than this is a wall (default 45°)
                	floor_snap_length = 12.0             # px (3D: metres, e.g. 0.3): stay on the ground going downhill
                	floor_stop_on_slope = true           # the default: don't slide down while standing still
                	floor_constant_speed = true          # same speed up and down slopes
                ```
                Why: with the default 1 px snap, a body running down a 30° slope at 220 px/s was
                in the air for 124 of 147 frames (so `is_on_floor()` and jumps fail); with 12 px,
                0 frames. Godot 4 skips snapping by itself while the velocity points away from
                the floor, so never zero it to jump. With `floor_stop_on_slope = false` and
                gravity applied every frame, an idle body slid 11.7 px down a 30° slope in
                100 frames; with `true`, 0 px.

                ### 13. One-way platforms

                Wrong:
                ```gdscript
                extends CharacterBody2D

                func _physics_process(_delta: float) -> void:
                	if Input.is_action_pressed("move_down") and Input.is_action_just_pressed("jump"):
                		collision_mask = 0   # drops through the platform AND the solid floor below it
                	move_and_slide()
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                const PLATFORM_LAYER := 3   # one-way platforms only; solid ground stays on layer 1
                const DROP_TIME := 0.25     # s
                var drop_left := 0.0

                func _physics_process(delta: float) -> void:
                	if Input.is_action_pressed("move_down") and Input.is_action_just_pressed("jump") and is_on_floor():
                		drop_left = DROP_TIME
                	drop_left = maxf(drop_left - delta, 0.0)
                	set_collision_mask_value(PLATFORM_LAYER, drop_left == 0.0)
                	move_and_slide()
                ```
                Why: a platform is a StaticBody2D on its own layer whose CollisionShape2D has
                `one_way_collision = true`: bodies pass up through it and land on top (the
                side the shape's local up points to). Verified: a jump went up through a
                platform and landed on it; turning off mask layer 3 for 15 frames dropped the
                body onto the ground below. `one_way_collision` exists only in 2D; in 3D, turn
                the platform's collision off while the player is below it. Raise
                `one_way_collision_margin` (default 1 px) if fast falls pass through.

                ### 14. Collision layer numbers vs bit values

                Wrong:
                ```gdscript
                extends Area2D

                func _ready() -> void:
                	collision_mask = 3   # meant "layer 3"; this is layers 1 AND 2
                ```
                Right:
                ```gdscript
                extends Area2D

                const WORLD := 1
                const PLAYER := 2
                const ENEMIES := 3

                func _ready() -> void:
                	collision_layer = 0
                	set_collision_layer_value(ENEMIES, true)   # what this object IS
                	collision_mask = 0
                	set_collision_mask_value(PLAYER, true)     # what it detects or bumps into
                	set_collision_mask_value(WORLD, true)
                	# the same with bit values: layer N is the bit 1 << (N - 1)
                	collision_mask = (1 << (PLAYER - 1)) | (1 << (WORLD - 1))   # = 2 | 1 = 3
                ```
                Why: `collision_layer` and `collision_mask` are bit fields: layer 1 is 1, layer
                2 is 2, layer 3 is 4, layer N is `1 << (N - 1)`. Verified: `collision_layer = 3`
                turns on layers 1 and 2, and `set_collision_mask_value(3, true)` on a default
                body gives mask 5. An Area2D's `body_entered` fires only when its mask includes
                the body's layer. Name the layers in Project Settings > Layer Names.

                ## Architecture

                ### 15. Call down, signal up

                Wrong:
                ```gdscript
                extends CharacterBody2D

                var health := 10

                func take_damage(amount: int) -> void:
                	health -= amount
                	get_node("/root/Main/HUD/HealthLabel").text = str(health)   # breaks when the scene tree changes
                ```
                Right (the player only announces):
                ```gdscript
                extends CharacterBody2D

                signal health_changed(new_health: int)

                var health := 10

                func take_damage(amount: int) -> void:
                	health = maxi(health - amount, 0)
                	health_changed.emit(health)
                ```
                Right (the parent that owns both wires them):
                ```gdscript
                extends Node

                @onready var player: CharacterBody2D = $Player
                @onready var health_label: Label = $HUD/HealthLabel

                func _ready() -> void:
                	player.health_changed.connect(_on_player_health_changed)

                func _on_player_health_changed(new_health: int) -> void:
                	health_label.text = str(new_health)
                ```
                Why: a node may call methods on its children (down) and emits signals for its
                parent (up); it never reaches up or sideways with `get_parent()` chains or
                absolute paths. Then a scene runs on its own and can move in the tree. For
                truly global events use an autoload "event bus" with signals.

                ### 16. A Resource is shared by everything that loads it

                ```gdscript
                class_name EnemyStats
                extends Resource

                @export var max_health: int = 10
                @export var speed: float = 80.0
                ```
                Wrong:
                ```gdscript
                extends CharacterBody2D

                @export var stats: EnemyStats   # the same enemy_stats.tres on every enemy

                func take_damage(amount: int) -> void:
                	stats.max_health -= amount   # every enemy using that file loses health
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                @export var stats: EnemyStats
                var health: int   # per-instance state lives on the node

                func _ready() -> void:
                	health = stats.max_health
                	# If the resource itself must change per enemy, give this one its own copy:
                	# stats = stats.duplicate() as EnemyStats   (duplicate(true) also copies sub-resources)

                func take_damage(amount: int) -> void:
                	health = maxi(health - amount, 0)
                ```
                Why: Godot caches resources: two `load("res://enemy_stats.tres")` calls return
                the same object (verified), and every scene that references the file shares it.
                Keep the resource as read-only data, call `duplicate()`, or tick "Local to
                Scene" (`resource_local_to_scene`) so each instanced scene gets its own copy.

                ### 17. Saving keeps types (JSON doesn't)

                Wrong:
                ```gdscript
                extends Node

                func save(player: Node2D, coins: int) -> void:
                	var file := FileAccess.open("user://save.json", FileAccess.WRITE)
                	file.store_string(JSON.stringify({"position": player.position, "coins": coins}))

                func load_save(player: Node2D) -> int:
                	var data: Dictionary = JSON.parse_string(FileAccess.get_file_as_string("user://save.json"))
                	player.position = data["position"]   # the String "(3.5, -2.0)" now: error
                	return data["coins"]                 # 12.0, a float
                ```
                Right:
                ```gdscript
                extends Node

                const SAVE_PATH := "user://save.dat"

                func save(player: Node2D, coins: int) -> void:
                	var file := FileAccess.open(SAVE_PATH, FileAccess.WRITE)
                	file.store_var({"position": player.position, "coins": coins})

                func load_save(player: Node2D) -> int:
                	if not FileAccess.file_exists(SAVE_PATH):
                		return 0
                	var file := FileAccess.open(SAVE_PATH, FileAccess.READ)
                	var data: Dictionary = file.get_var()   # never get_var(true): that decodes objects
                	player.position = data.get("position", Vector2.ZERO)
                	return data.get("coins", 0)
                ```
                Why: verified: a JSON round trip turned `Vector2(3.5, -2)` into the String
                "(3.5, -2.0)" and `12` into `12.0`. `store_var`/`get_var` kept Vector2, int,
                float, Color, `Array[String]` and Vector2i keys. Other type-safe options:
                `var_to_str`/`str_to_var` (readable text), `ConfigFile` (settings:
                `set_value(section, key, value)`, `save(path)`), or `JSON.from_native(data)`
                with `JSON.to_native(...)` if it must be JSON. Save to `user://`, never
                `res://` (read-only in an exported game). `save_game.gd` is a full autoload.

                ### 18. State machines: enum + match, with hysteresis

                Wrong:
                ```gdscript
                extends CharacterBody2D

                @export var player: Node2D
                var chasing := false

                func _physics_process(_delta: float) -> void:
                	chasing = global_position.distance_to(player.global_position) < 150.0   # flickers at 150
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                enum State { IDLE, CHASE }

                const CHASE_START := 150.0   # px: start chasing inside this
                const CHASE_STOP := 220.0    # px: give up only beyond this
                const SPEED := 90.0

                @export var player: Node2D
                var state: State = State.IDLE

                func _physics_process(_delta: float) -> void:
                	var dist := global_position.distance_to(player.global_position)
                	match state:
                		State.IDLE:
                			velocity = Vector2.ZERO
                			if dist < CHASE_START:
                				state = State.CHASE
                		State.CHASE:
                			velocity = global_position.direction_to(player.global_position) * SPEED
                			if dist > CHASE_STOP:
                				state = State.IDLE
                	move_and_slide()
                ```
                Why: with one threshold, an enemy at the edge switches state every frame
                (animations restart, sounds stutter). Two thresholds (or a minimum time in a
                state, counted in seconds) give it hysteresis. An `enum` plus `match` keeps
                every state's code in one place; for big machines use one node per state.

                ### 19. Cooldowns: a Timer or seconds

                Wrong:
                ```gdscript
                extends Node2D

                var cooldown := 0

                func _physics_process(_delta: float) -> void:
                	if cooldown > 0:
                		cooldown -= 1   # frames: 0.25 s at 60 Hz, 0.1 s at 144 Hz
                	if Input.is_action_pressed("fire") and cooldown == 0:
                		shoot()
                		cooldown = 15

                func shoot() -> void:
                	pass
                ```
                Right (seconds):
                ```gdscript
                extends Node2D

                const FIRE_COOLDOWN := 0.25   # s
                var cooldown_left := 0.0

                func _physics_process(delta: float) -> void:
                	cooldown_left = maxf(cooldown_left - delta, 0.0)
                	if Input.is_action_pressed("fire") and cooldown_left == 0.0:
                		shoot()
                		cooldown_left = FIRE_COOLDOWN

                func shoot() -> void:
                	pass
                ```
                Right (a Timer child with `one_shot = true`):
                ```gdscript
                extends Node2D

                @onready var cooldown: Timer = $Cooldown

                func _physics_process(_delta: float) -> void:
                	if Input.is_action_pressed("fire") and cooldown.is_stopped():
                		shoot()
                		cooldown.start(0.25)

                func shoot() -> void:
                	pass
                ```
                Why: frame counters change length with the frame rate (habit 5). Avoid
                `await get_tree().create_timer(0.25).timeout` inside `_physics_process` for
                cooldowns: every frame starts another waiting coroutine.

                ## Typed GDScript

                ### 20. Types on variables, parameters and returns

                Wrong:
                ```gdscript
                extends CharacterBody2D

                var speed = 200
                var target

                func take_damage(amount):
                	speed -= amount
                ```
                Right:
                ```gdscript
                extends CharacterBody2D

                var speed: float = 200.0
                var target: Node2D
                var direction := Vector2.ZERO          # := infers Vector2
                var enemies: Array[Node2D] = []
                var scores: Dictionary[String, int] = {}

                func take_damage(amount: int) -> void:
                	speed -= amount

                func get_speed() -> float:
                	return speed
                ```
                Why: types catch mistakes when the script loads instead of mid-game, make the
                editor's completion work, and run faster. Pitfalls: `var speed := 200` is an
                int, so `speed = 150.5` stores 150 (write `200.0`); `var hp := data["hp"]` doesn't
                parse because a Dictionary value has no known type (write `var hp: int = data["hp"]`);
                `5 / 2` is 2 (write `5 / 2.0`). To enforce types, set Project Settings > Debug >
                GDScript > Untyped Declaration to Error.
                """,
        },
    };
}
