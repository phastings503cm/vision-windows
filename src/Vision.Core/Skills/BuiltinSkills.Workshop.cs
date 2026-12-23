namespace Vision.Core;

// MARK: - Builtin skill: the Model Workshop
//
// model-workshop walks the user from a model file to their own private version of it with Periscope: inspect the file, fill
// knowledge packs (Godot's docs, books they own, their accepted answers), let Godot judge the code, plan, build, report
// honestly, rebuild on a newer base; the private LoRA path and cloud training for the models Periscope can't train here.
// Vision for macOS's BuiltinSkillsWorkshop.swift (modelWorkshop), with Windows' paths (%USERPROFILE%\KnowledgePacks,
// %USERPROFILE%\.periscope) and "this PC". "/workshop" runs it (Aliases). The text is generated from the Mac's skill
// folder; edit it here directly.

public static partial class BuiltinSkills
{
    /// <summary>Short names that run a builtin skill: "/workshop my.gguf" runs model-workshop.</summary>
    public static IReadOnlyDictionary<string, string> Aliases { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["workshop"] = "model-workshop",
    };

    /// <summary>The skill slug "/word" runs: the word itself when a skill has that slug (a user's own skill wins), else the
    /// builtin it's an alias for (when that one is on).</summary>
    public static string Resolve(string slug, IReadOnlySet<string> available)
    {
        if (available.Contains(slug)) return slug;
        if (Aliases.TryGetValue(slug, out var target) && available.Contains(target)) return target;
        return slug;
    }

    // MARK: - model-workshop

    public static BuiltinSkill ModelWorkshop { get; } = new("model-workshop",
        """"
        ---
        name: model-workshop
        description: >-
          Make the user's own private version of a local model (Qwen, GLM, Gemma) that
          knows what they want: Godot 4, their books, their answers. Use when they ask
          to teach, train or fine-tune it (LoRA on their Spark or rented GPUs), add
          knowledge, rebuild it, or feed it books, PDFs or docs. Uses Periscope.
        argument-hint: "[path to a .gguf model file] [what it should learn]"
        ---

        # What this is

        The user keeps what a model should know in **knowledge packs**: plain files
        in `%USERPROFILE%\KnowledgePacks`, the permanent copy that outlives any model. From a pack
        and a model file, Periscope builds a **variant**, the user's own version of
        that model, and records a recipe so the variant can be rebuilt when a newer
        base model comes out. Vision also puts the packs' confirmed facts into every
        chat (retrieval), which works with ANY model, including ones that can't be
        trained here.

        Be a patient guide. The user is a Python programmer, not an ML researcher. Use
        plain words. Show the exact command or call for each step, so they can repeat
        it without you. Never claim a model "learned" something unless a scorecard
        verdict says so.

        # The flow (do the steps in order and skip what's already done)

        1. **Periscope running?** Call `periscope` GET `/status`. If the tool is missing
           or Periscope doesn't answer, ask the user to open the Periscope app (its engine
           writes `%USERPROFILE%\.periscope\engine.json`). Every step also has a CLI form
           (`python -m periscope.packs ...`, see `reference.md`) that runs without the app.
        2. **The model file.** Get the path to their `.gguf` (ask, or `GET /models`).
           Call POST `/variants/inspect {model_path}` and tell them in one or two
           sentences what it is and which path applies. Go by what this Periscope answers
           (`supported.how` and `methods`), never by a list you remember: what it can open
           depends on its version, and newer ones open far more.
           - **compile**: it trains the packs into a copy of the weights and exports a new
             GGUF.
           - **local-lora**: the model is large, so Periscope reads it piece by piece from
             its file and trains a small **adapter** next to it, on this PC. Nothing is
             sent anywhere and the model file stays as it is; llama.cpp loads both. The
             plan (step 8) says how long it takes on this machine and whether it is worth
             it: read that out before building. Models larger than the memory work too,
             only slower. On Windows, Periscope answers for this PC: what it can train
             here, and how long it takes, can differ from what it says on a Mac, so never
             quote a Mac's numbers; read this PC's plan.
           - **retrieval only**: this Periscope can't train the model here, so Vision
             serves the pack in every chat and Periscope measures how much that helps.
             Say WHY, from the `reason` field. If it says the family isn't supported, a
             newer Periscope may well open it: suggest updating first. For Qwen4 and
             GLM-5.3-Flash there is also the **private LoRA path** below, on other
             machines, but only once the benchmark (step 6) shows retrieval isn't enough.
        3. **What it should know.** `knowledge_search` with an empty query lists the packs.
           Create or choose one. Sources, any mix:
           - Their own answers from chats: `knowledge_add`, or "Teach This Answer to My
             Models" on a reply. Use `confirmed: true` only when the user explicitly
             approved the item.
           - Godot's official docs: POST `/packs/seed/godot-docs {version: "4.8-stable"}`
             (a job). It creates "Godot 4.8 (official docs)" with confirmed facts and
             ready-made test questions. Then POST `/packs/seed/godot-manual {version:
             "4.8-stable"}` (a job) adds the manual's best-practice pages to that pack
             (`pages: [...]` picks pages).
           - Godot's official demo projects: POST `/packs/seed/godot-demos {version:
             "4.8-stable", demos: "curated"}` (a job; `"all"` or a list of names) imports
             working code into "Godot 4.8 (official demos)" (`pack` names another).
           - Game feel: POST `/packs/seed/game-feel {confirm: false, with_references: true}`
             (a job) creates "Game feel & 3Cs" (coyote time, jump buffer, camera
             smoothing and shake, frame-rate independence). Pass `confirm: true` only
             after the user has read the facts and approved them.
           - Books they own: POST `/packs/{pack}/import/book {paths: [...]}` (a job).
             EPUB, PDF, or photos/scans (JPG/PNG) of print pages. See **Books** below.
           - PDFs: POST `/packs/{pack}/import/pdf {paths: [...]}`.
        4. **Review.** Imported facts arrive as *proposed*. Show the user a sample
           (`GET /packs/{pack}/facts?status=proposed`), and confirm the ones they
           approve: POST `/packs/{pack}/facts/confirm {ids}`. Only confirmed facts are
           served in chats and trained.
        5. **Godot as the judge** (for Godot packs). `GET /godot` (POST `/godot/install` if
           it's missing). Then:
           - POST `/packs/{pack}/godot/verify`: Godot parse-checks every code sample in
             the pack and marks broken (often Godot 3) code.
           - POST `/packs/{pack}/godot/loop {task, n}`: generates candidate scripts for a
             movement or camera task, Godot runs each one headless, and the passing ones
             become confirmed behaviours (failing ones become "don't do this" pairs).
             `GET /godot/tasks` lists the tasks (camera-relative WASD, 2D top-down,
             platformer, mouse-look clamp, facing, and the game-feel and frame-rate tasks).
           - POST `/packs/{pack}/godot/references {tasks}` (a job): the suite's own
             reference answers, which pass Godot's checks, become confirmed behaviours.
           - Check one script: POST `/godot/check {code, strict: "typed"}` adds Godot's
             warnings for untyped code (`"all"`: every warning). POST `/godot/lint {code}`
             returns findings (`line, rule, severity, message, hint`) for Godot 3 code,
             missing delta, constant lerp weights and other habits.
        6. **The Godot benchmark: how good is the model at Godot, and does context
           fix it?** POST
           `/godot/bench {target_url, model, conditions: ["closed", "rules", "retrieval",
           "rules+retrieval"], packs, n: 3}` (a job; `tasks` and `thinking` optional).
           Each task is judged by Godot itself. *closed* is the model alone, *rules* adds
           the skill's rules to the prompt, *retrieval* adds the packs' facts. Report the
           pass rate per condition (`GET /godot/bench/{id}`; `GET /godot/bench` lists
           earlier runs). If rules or retrieval fix the failures, that's the answer: Vision
           already serves them in every chat, with any model, and nothing needs training.
        7. **Tests.** A pack needs held-out test questions before anything is trained
           or scored: POST `/packs/{pack}/tests` (needs a teacher model), or use the
           probes the docs pack ships with.
        8. **Plan.** POST `/variants/plan {model_path, packs: [...]}`. Show the `summary`,
           the steps with their commands, and anything `missing`. If the user wants it
           friendlier, POST `/variants/explain {plan}` (AI help through the teacher model).
        9. **Build.** POST `/variants/build {name, model_path, packs, register}` with
           `wait` (it trains, then scores base vs compiled, and promotes only if the
           verdict says it helped). A **local-lora** build can take hours: start it, tell
           the user the estimate, and look at the job now and then instead of waiting on
           it. For retrieval-only models it records the recipe and trains nothing. That's
           expected, so say so.
        10. **Report honestly.** Give the verdict and its reasons, the scorecard numbers
           (closed-book / with retrieval / compiled / compiled + retrieval), and the
           output paths (GGUF, Ollama name, Modelfile; for an adapter its file and the
           `llama-server` command from the report, thinking off, because that is how it was
           trained and tested). If the verdict says "don't
           keep", say the pack still works through retrieval, and suggest more or better
           behaviours or more steps.
        11. **A newer base model came out:** POST `/variants/{slug}/rebuild {model_path}`.
            The same packs are re-applied at their current versions, and both bases are
            recorded. Nothing trained for one checkpoint carries over to another, which
            is why the packs are the permanent copy.

        # Private LoRA: Qwen4 and GLM-5.3-Flash (only after the benchmark)

        Only when `/variants/inspect` says the model can't be trained here, the plan says
        the PC would take too long, or the user wants the PC free: this path trains a
        LoRA adapter on other machines and brings it home. What ran, on tiny models on CPU:
        the training export, `train_lora.py`, the GGUF conversion, `lora fuse`,
        `lora merge` and `/lora/eval`. Unsloth (route `gguf`) ran only against a
        stand-in, the EXL3 conversion and `variant.sh` on a Spark haven't run anywhere,
        the cloud providers only against stand-ins, and
        **nothing has run on Qwen4, GLM-5.3-Flash, a DGX Spark or a real cloud service**.
        Say so, and call each step "to check on your Spark".

        0. **Benchmark first.** Score the pack (`/packs/{pack}/score`) and run the Godot
           benchmark (step 6) on the model they serve today. Train only when closed-book
           is clearly short, retrieval and the rules don't close the gap (or they need it
           without that context), and the packs have confirmed behaviours plus held-out
           tests. A LoRA learns behaviours (habits, style, Godot 4 not 3) best; single
           facts are retrieval's job.
        1. **Recipe.** POST `/lora/recipe {model: "qwen4" or "glm", packs, base_gguf,
           base_hf}` (a job; `model: "auto"` reads the GGUF header). It writes one folder
           (`<packs root>/_lora/<slug>/`, or `out`): `data/` (the training export),
           `train_lora.py`, `convert_and_serve.sh`, `recipe.env`, `README.md`,
           `recipe.json`. `GET /lora/recipes` lists them. Nothing is uploaded; packs from
           books they own make a recipe marked private, for their own training only.

        **Qwen4 35B-A3B, on their Spark** (nothing leaves their machines):

        2. Copy the folder to the Spark, stop the served model (training needs its
           memory), install `requirements-spark.txt` in a venv and run the README's train
           command. Route `gguf` (what the recipe picks when it has their GGUF): Unsloth
           trains on the quantized GGUF they serve, the route that fits one Spark; here
           it has only run against a stand-in Unsloth. Route `lora16` (a 16-bit
           attention-only LoRA with transformers + PEFT) does NOT fit a Spark: Qwen4 is
           ~56B parameters with its PLE table, so it needs about 130-134 GB. It is the
           fallback for a rented H200 141GB or 2x H100 80GB (cloud training below, which
           uploads their data), or about 84 GB on a box that keeps the PLE table off the
           GPU (`ple_offload`; `train_lora.py` doesn't do that by itself).
        3. `./convert_and_serve.sh qwen4` (`DRY_RUN=1` prints it first): llama.cpp's
           `convert_lora_to_gguf.py`, then `lora fuse adapter.gguf --base SERVED.gguf
           --out adapter-fused.gguf` (llama.cpp refuses Qwen4's split
           `in_proj_qkv`/`in_proj_z` adapters until they're fused into the GGUF's
           `attn_qkv_gate`), then `llama-server -m SERVED.gguf --lora adapter-fused.gguf`.
           Never train routed experts: llama.cpp can't load expert LoRAs (the merge
           route is the way out).
        4. **Verdict**: POST `/lora/eval {url, model, toggle_lora: true, packs, recipe}`
           (a job) switches the adapter off, then on, in the same llama-server and
           scores both on the held-out tests and the Godot tasks. A server started with
           `--api-key` needs `api_key_env`: the name of the variable holding the key,
           never the key itself.

        **GLM-5.3-Flash, trained on rented GPUs, served on one Spark** (320B: a 16-bit
        LoRA needs about 768 GB of GPU memory, one 8x H200 or 8x B200 machine):

        2. Train it with **cloud training** below (`ssh` to a rented box, or `hf-jobs`).
           Not Together or Fireworks: they offer GLM-5.3, not GLM-5.3-Flash, and an
           adapter trained on one doesn't fit the other.
        3. Home again: `lora merge --base-hf GLM_DIR --adapter ADAPTER --out MERGED
           --dtype bf16` (shard by shard, low memory), then `lora exl3-command --merged
           MERGED --out EXL3` (prints the exllamav3 command, 2.5 bpw; it needs a CUDA GPU),
           then in their `glm-5.3-flash-1210-dgx-spark` checkout: `./scripts/variant.sh
           check EXL3`, `./scripts/variant.sh use EXL3 NAME`, `./start.sh restart` (it
           answers as `GLM-5.3-Flash-NAME`; `./scripts/variant.sh stock` goes back).
        4. **Verdict**: one Spark holds one GLM, so score the stock model first and save
           it: `/lora/eval {url, model: "GLM-5.3-Flash", kind: "tensorfold",
           save_base_report: true, packs, recipe}`; after switching, `/lora/eval
           {url, model: "GLM-5.3-Flash-NAME", kind: "tensorfold",
           against_report: "latest", recipe}`. Against the stock EXL3 the difference
           is the adapter plus a different quantization: say so.

        Report the verdict as Periscope gives it: keep the adapter only if `verdict.keep`
        is true, with its reasons. If not, take it out (no `--lora`, or `variant.sh
        stock`): the packs still work through retrieval.

        # Cloud training: rented GPUs (it uploads their data, so they decide)

        Providers: `hf-jobs` (Hugging Face Jobs), `together` (Together AI), `fireworks`
        (Fireworks AI; the variant may stay hosted there), `ssh` (any GPU machine they
        can SSH into: a rented box, a second Spark). Built from the services' docs and
        tested against stand-ins, **not yet run against the real services**: say so.

        1. GET `/lora/cloud/providers` shows which are set up. **Never ask for an API key
           in chat and never send one**: the user adds it in Periscope themselves (the
           Workshop's Private LoRA panel, Train in the cloud, Add key…; or
           `python -m periscope.packs lora cloud login PROVIDER`). The tool refuses
           `/lora/cloud/login`.
        2. POST `/lora/cloud/plan {recipe, provider, options}` uploads nothing. Show the
           user `consent.text` word for word, the notes and warnings, the cost estimate,
           and say plainly when `consent.private_data` is true (text from books they own).
        3. Only after they say yes in this chat: POST `/lora/cloud/submit {recipe,
           provider, options, consent}` with the SAME options and the plan's `consent`
           block, `uploads_ok: true`. Book text needs a second, separate yes:
           `private_data_ok: true` only when they agreed to send their books' text to
           that provider. Outside full access, Vision asks them again before sending
           (twice for book text), quoting Periscope's own plan, which it fetches itself;
           it refuses a consent block whose text or binding isn't the plan's. Under full
           access nobody is asked, so their yes in this chat is the only one: never
           submit without it. If they decline, stop: no retry, no other way to upload.
           A changed plan is refused ("Nothing was sent"): plan again.
        4. GET `/lora/cloud/jobs/{id}` for the state (`?logs=200` adds the log's end;
           `id` is the submit's `id`). POST `/lora/cloud/jobs/{id}/fetch`
           (a job) brings the adapter into `<recipe>/cloud/results/` and returns
           `next_steps`: give them those commands as they are (they lead to step 3 and 4
           above).
        5. Once the adapter is home, suggest POST `/lora/cloud/jobs/{id}/forget` (it
           deletes the uploaded data there); `.../cancel` stops a running job.
           `delete_adapter` (hf-jobs), `forget_model` or `forget_job` (fireworks) also
           delete what the paid run made, so only after fetch (Vision asks first). An
           hf-jobs job forgotten without `delete_adapter` follows what it was submitted
           with: send `delete_adapter: false` to keep the adapter's repository.

        # Books: the rules (enforce them, don't just mention them)

        - Only books the user owns, for their own private use. Packs built from them are
          marked `personal-copy`, and Periscope refuses to export or share them without
          an explicit force flag. Never offer to share, upload or publish them.
        - **No DRM removal, ever.** If Periscope reports a DRM-protected EPUB, tell the user
          to use a DRM-free copy, or to photograph or scan pages of their print copy. Don't
          suggest tools or tricks to strip DRM.
        - Book pages are read by a **local** reader model by default. Pass
          `allow_hosted: true` only if the user explicitly agreed to send that book's
          pages to the named hosted service in this conversation.
        - The same for anything else that sends text from their books out: a score,
          benchmark or `/lora/eval` against a model outside their machines needs
          `allow_hosted: true` (Periscope refuses those for a book pack without it), and
          cloud training needs `private_data_ok: true`. Set either only after the user
          said yes to exactly that in this chat. Vision asks them too, for `"true"` or
          `1` as much as for `true`, but not under full access: there nobody is asked.

        # Honest limits (say these plainly when they apply)

        - Retrieval (Vision putting pack facts into the prompt) beats weight editing
          for facts on most tests, and works with every model. Training is for
          *behaviours* (how to answer, style, Godot 4 habits) and only on models
          this Periscope can open: `/variants/inspect` says.
        - A compiled variant is kept only if it scores better on held-out tests without
          breaking unrelated answers. That's the verdict's job, not yours.
        - Large models (Qwen4 35B-A3B, GLM-5.3-Flash and others of their size) are trained
          as an adapter, read piece by piece from the drive. Periscope's estimates for them
          are worked out, not yet measured on the real files, so say "about" and check the
          first minutes of a job against the estimate. An older Periscope answers
          retrieval only for them; update it.
        - The private LoRA path has not run on the real Qwen4 or GLM-5.3-Flash either:
          Qwen4 on the Spark with Unsloth on its GGUF (run only against a stand-in so
          far), or as a 16-bit LoRA on rented GPUs; GLM-5.3-Flash on rented GPUs, then
          merge and EXL3 on the Spark.
        - An adapter says nothing about answers with thinking on: it is trained and tested
          with thinking off.

        `read_file` the bundled `reference.md` for every route, its CLI twin, and what a
        pack folder contains.
        """")
    {
        Files = new Dictionary<string, string>
        {
            ["reference.md"] =
                """"
                # Model Workshop reference

                Each route is called with the `periscope` tool (`method`, `path`, `body`, and
                `wait` seconds for jobs). Each command runs in a terminal from Periscope's
                `engine/` folder, using Periscope's Python. Jobs return `{id, done: false}`: pass
                `wait`, or poll `GET /jobs/{id}`.

                ## Model files and variants

                | What | Route | CLI |
                |---|---|---|
                | What is this model, and can it be trained here? | POST `/variants/inspect {model_path}` | `python -m periscope.packs variant inspect MODEL.gguf` |
                | Plan a variant | POST `/variants/plan {model_path, packs: [..]}` | `python -m periscope.packs variant plan MODEL.gguf --packs a,b` |
                | Friendly step-by-step (AI help) | POST `/variants/explain {plan}` | `python -m periscope.packs variant explain MODEL.gguf --packs a,b` |
                | Build it (job) | POST `/variants/build {name, model_path, packs, register, force}` | `python -m periscope.packs variant build NAME --model MODEL.gguf --packs a,b [--no-register]` |
                | List / show recipes | GET `/variants`, GET `/variants/{slug}` | `variant list`, `variant show SLUG` |
                | Rebuild on a newer base (job) | POST `/variants/{slug}/rebuild {model_path}` | `variant rebuild SLUG --model NEW.gguf` |
                | Fingerprint a file | GET `/fingerprint?path=...` | `python -m periscope.packs fingerprint MODEL.gguf` |

                A variant recipe (`model-variant/1`) lives in
                `%USERPROFILE%\KnowledgePacks\variants\<slug>\variant.json`. It holds the base model's path
                and fingerprint, the packs and their versions, the method (compile or
                retrieval), and every build's outputs and verdict. Rebuilding re-applies the
                packs to a new base. It never reuses weights trained for an older checkpoint.

                ## Knowledge packs

                | What | Route | CLI |
                |---|---|---|
                | List packs | GET `/packs` | `python -m periscope.packs list` |
                | One pack | GET `/packs/{pack}` | `python -m periscope.packs show PACK` |
                | Proposed facts | GET `/packs/{pack}/facts?status=proposed` | `python -m periscope.packs facts PACK --status proposed` |
                | Confirm facts | POST `/packs/{pack}/facts/confirm {ids}` | `python -m periscope.packs confirm PACK ID...` (`--all-proposed` after reading them) |
                | Build test questions (job) | POST `/packs/{pack}/tests {}` | `python -m periscope.packs build-tests PACK` |
                | Score a model (job) | POST `/packs/{pack}/score {target_url, model, conditions}` | `python -m periscope.packs score PACK --target-url URL --model NAME` |
                | Compile into the loaded model (job) | POST `/packs/{pack}/compile {steps}` | `python -m periscope.packs compile PACK --model MODEL.gguf` |
                | Promote to a new GGUF (job) | POST `/packs/{pack}/promote {name}` | `python -m periscope.packs promote PACK --to NAME [--no-register]` |
                | Import PDFs (job) | POST `/packs/{pack}/import/pdf {paths}` | `python -m periscope.packs import-pdf PACK FILE.pdf...` |
                | Import a book (job) | POST `/packs/{pack}/import/book {paths, allow_hosted}` | `python -m periscope.packs import-book PACK BOOK.epub` (or `.pdf`, or page photos `.jpg`/`.png`) |
                | Teacher model | GET/POST `/teacher {base_url, model}` | `--teacher-url`, `--teacher-model` |

                Run `python -m periscope.packs --help` (and `<command> --help`) for the exact
                flags. They're written for a Python programmer.

                ## Godot

                | What | Route | CLI |
                |---|---|---|
                | Is Godot installed? | GET `/godot` | `python -m periscope.packs godot info` |
                | Install Godot 4.8 (job) | POST `/godot/install` | `python -m periscope.packs godot install` |
                | Parse-check code | POST `/godot/check {code}` | `python -m periscope.packs godot check FILE.gd` |
                | Movement/camera tasks | GET `/godot/tasks` | `python -m periscope.packs godot tasks` |
                | Run a task against a script | POST `/godot/run {task, code}` | `python -m periscope.packs godot run TASK FILE.gd` |
                | Check all code in a pack (job) | POST `/packs/{pack}/godot/verify` | `python -m periscope.packs verify-code PACK` |
                | Generate, judge and keep (job) | POST `/packs/{pack}/godot/loop {task, n, generator}` | `python -m periscope.packs teach-godot PACK TASK --n 4` |
                | Seed the official docs pack (job) | POST `/packs/seed/godot-docs {version}` | `python -m periscope.packs seed-godot-docs --version 4.8-stable` |
                | Add the manual's best practices (job) | POST `/packs/seed/godot-manual {version, pages}` | `seed-godot-manual` |
                | Import the official demo projects (job) | POST `/packs/seed/godot-demos {version, demos, pack}` | `import-godot-demos` |
                | The game-feel pack, "Game feel & 3Cs" (job) | POST `/packs/seed/game-feel {confirm, with_references}` | `seed-game-feel` |
                | The suite's reference answers as confirmed behaviours (job) | POST `/packs/{pack}/godot/references {tasks}` | `seed-godot-references` |
                | Strict check: Godot's warnings too (`strict`: null, "typed" or "all") | POST `/godot/check {code, strict}` | `godot check FILE.gd --strict typed` |
                | Lint: delta, lerp weights, Godot 3 code and other habits | POST `/godot/lint {code}` → `{findings: [{line, rule, severity, message, hint}]}` | `godot lint` |
                | Lint every script in a pack (job; records the findings in the pack unless `write: false`) | POST `/packs/{pack}/lint {write}` | `lint-pack PACK [--dry-run] [--json]` |
                | The game-feel review checklist | GET `/packs/game-feel/checklist?topic=camera&format=text` | `game-feel checklist --topic camera` |

                The CLI forms, with every flag:
                ```
                python -m periscope.packs seed-godot-manual [--version 4.8-stable] [--pages PATH,...]
                python -m periscope.packs import-godot-demos [--pack "Godot 4.8 (official demos)"] [--demos curated|all|a,b] [--version 4.8-stable]
                python -m periscope.packs seed-game-feel [--confirm] [--no-references]
                python -m periscope.packs seed-godot-references PACK [--tasks a,b]
                python -m periscope.packs godot check FILE.gd [--strict typed|all]
                python -m periscope.packs godot lint FILE.gd [--json]
                ```
                `seed-godot-manual` adds to "Godot 4.8 (official docs)". `seed-game-feel` leaves
                its facts proposed unless `--confirm` (only after the user approved them).

                ## The Godot benchmark: how good is my model at Godot, and does context fix it?

                | What | Route | CLI |
                |---|---|---|
                | Run it (job; a `godot-bench/1` report) | POST `/godot/bench {target_url, model, tasks, n, conditions, packs, thinking}` | `godot bench` |
                | Earlier runs | GET `/godot/bench` → `{reports: [{id, model, created, overall}]}` | `godot bench-list` |
                | One report | GET `/godot/bench/{id}` | |
                | Compare two runs | GET `/godot/bench/compare?a=ID&b=ID` | `godot bench-compare A.json B.json` |

                ```
                python -m periscope.packs godot bench --target-url URL --model NAME [--tasks a,b] [--n 3] [--conditions closed,rules,retrieval,rules+retrieval] [--packs a,b] [--thinking]
                python -m periscope.packs godot bench-compare A.json B.json
                python -m periscope.packs godot bench-list
                ```
                Conditions: `closed` is the model alone; `rules` puts the skill's Godot rules in
                the prompt; `retrieval` adds the facts of `packs`; `rules+retrieval` both. Every
                answer is judged by Godot (parse, then the task's headless check), `n` times per
                task. `GET /godot/tasks` lists the tasks, including 16 game-feel, camera,
                physics and architecture ones. Read the report as: what the model gets wrong on
                its own, and how much of that the context Vision already serves fixes. Compile
                only for what context can't fix.

                ## Private LoRA: Qwen4 on the Spark, GLM-5.3-Flash on rented GPUs

                Benchmark first (`score`, `godot bench`): train only what retrieval and the rules
                can't fix. What ran, on tiny models on CPU: the export, `train_lora.py`, the GGUF
                conversion, `lora fuse`, `lora merge` and `lora eval`. Unsloth (route `gguf`) ran
                only against a stand-in; the EXL3 conversion and `variant.sh` on a Spark haven't
                run anywhere; the cloud providers only against stand-ins. None of it has run on
                Qwen4, GLM-5.3-Flash, a DGX Spark or a real cloud service.

                | What | Route | CLI |
                |---|---|---|
                | Export the packs as training data (job) | POST `/packs/training-export {packs, out, prefs, replay, facts}` | `export-training` |
                | Make a recipe folder (job) | POST `/lora/recipe {model, packs, out, base_gguf, base_hf, route}` | `lora recipe` |
                | List / show recipes | GET `/lora/recipes`, GET `/lora/recipes/{slug}` | `lora list` |
                | Qwen4: fuse the split adapters for llama.cpp | (CLI, on the Spark) | `lora fuse` |
                | Merge an adapter into the 16-bit weights | (CLI, low memory) | `lora merge` |
                | GLM: the exllamav3 command for EXL3 | (CLI) | `lora exl3-command` |
                | Base vs adapter, with a keep / don't-keep verdict (job) | POST `/lora/eval {url, model, adapter_url, adapter_model, toggle_lora, packs, godot, n}` (also `recipe`, `kind`, `api_key_env`) | `lora eval` |
                | One endpoint, one model at a time (GLM): save the stock model's report, then compare | POST `/lora/eval {url, model, save_base_report: true, ...}`, then `{url, model, against_report: "latest", ...}` | `lora eval --save-base-report`, then `--against-report latest` |

                ```
                python -m periscope.packs export-training PACK[,PACK...] --out DIR [--prefs] [--replay FILE.jsonl] [--no-facts] [--system TEXT]
                python -m periscope.packs lora recipe --packs a,b [--model auto|qwen4|glm] [--out DIR] [--base-gguf FILE.gguf] [--base-hf ID|DIR] [--route auto|lora16|gguf|merge|cloud]
                python -m periscope.packs lora list
                python -m periscope.packs lora fuse ADAPTER.gguf --base BASE.gguf --out FUSED.gguf [--dry-run] [--inspect] [--verify FUSED.gguf]
                python -m periscope.packs lora merge --base-hf DIR --adapter DIR --out DIR [--dtype bf16|fp16|fp32|base] [--dry-run]
                python -m periscope.packs lora exl3-command --merged DIR --out DIR [--bits 2.5] [--head-bits 6]
                python -m periscope.packs lora eval --url URL --model NAME (--adapter-url URL --adapter-model NAME | --toggle-lora | --save-base-report | --against-report ID|PATH|latest) [--packs a,b] [--recipe-dir DIR] [--kind openai|llama-server|tensorfold] [--api-key-env VAR] [--no-godot] [--n 3] [--allow-hosted]
                ```

                A recipe folder (`lora-recipe/1`) lives in `<root of the first pack>/_lora/<slug>/`
                (or `--out`): `recipe.json` (packs and versions, the base GGUF's fingerprint and
                architecture, the route, the settings, a history of remakes and evals), `data/`
                (`train.jsonl`, `prefs.jsonl`, `heldout.json`, `manifest.json`), the standalone
                `train_lora.py`, `convert_and_serve.sh` (`DRY_RUN=1` prints every command),
                `recipe.env` (your paths), `requirements-spark.txt` and a `README.md` whose steps
                are labelled "verified here", "official docs" or "to check". Nothing in it uploads
                anything. Routes: `gguf` (Qwen4 with its GGUF, the default: Unsloth trains on the
                quantized GGUF you serve, the route that fits one Spark; run here only against a
                stand-in Unsloth), `lora16` (a 16-bit attention-only LoRA with transformers +
                PEFT, run end to end on a tiny model; Qwen4's default only without a GGUF, and
                the fallback: for Qwen4 it needs about 130-134 GB, so a rented H200 141GB or 2x
                H100 80GB, or ~84 GB with the PLE table kept off the GPU, which `train_lora.py`
                doesn't do by itself), `merge` (the adapter merged and requantized), `cloud`
                (always, for GLM).

                Qwen4 after training: `convert_lora_to_gguf.py` (llama.cpp) → `lora fuse` (its
                GGUFs store `in_proj_qkv` + `in_proj_z` as one `attn_qkv_gate` tensor, which the
                converted adapter splits in two) → `llama-server -m SERVED.gguf --lora
                adapter-fused.gguf` → `lora eval --toggle-lora` (switches the adapter off and on
                through llama-server's `/lora-adapters`). Adapters that touch routed experts
                can't load in llama.cpp: merge them instead.

                GLM after training: `lora merge` (shard by shard; Z.AI's block-FP8 release is
                dequantized where the adapter touches it) → `lora exl3-command` (run what it
                prints, on a CUDA GPU) or `./scripts/variant.sh convert MERGED OUT` → in the
                `glm-5.3-flash-1210-dgx-spark` checkout `./scripts/variant.sh check DIR`,
                `./scripts/variant.sh use DIR NAME`, `./start.sh restart` (served as
                `GLM-5.3-Flash-NAME`; `./scripts/variant.sh stock` goes back) → `lora eval
                --save-base-report` while stock is served, `--against-report latest` after.

                ## Cloud training: renting the GPUs

                | What | Route | CLI |
                |---|---|---|
                | Providers, configured or not | GET `/lora/cloud/providers` | `lora cloud providers` |
                | Save a key (the user, never the model) | (refused by the `periscope` tool) | `lora cloud login PROVIDER` |
                | Check a key or a box | GET `/lora/cloud/providers/{name}?check=true` | `lora cloud check PROVIDER` |
                | Bases a service can tune | GET `/lora/cloud/providers/{name}?models=true` | `lora cloud models PROVIDER` |
                | Plan: what would leave, where, how long, the cost (uploads nothing) | POST `/lora/cloud/plan {recipe, provider, options}` | `lora cloud plan` |
                | Submit (uploads; outside full access Vision asks the user first, quoting Periscope's own plan) | POST `/lora/cloud/submit {recipe, provider, options, consent}` | `lora cloud submit` |
                | Every job, one job (`?logs=200` adds the log's end) | GET `/lora/cloud/jobs`, GET `/lora/cloud/jobs/{id}` | `lora cloud list`, `lora cloud status JOB`, `lora cloud logs JOB` |
                | Bring the adapter home (job; returns `next_steps`) | POST `/lora/cloud/jobs/{id}/fetch` | `lora cloud fetch JOB` |
                | Stop / delete the uploaded copies (`{delete_adapter, forget_model, forget_job}` also delete the results; Vision asks first) | POST `/lora/cloud/jobs/{id}/cancel`, `.../forget` | `lora cloud cancel JOB`, `lora cloud forget JOB` |

                ```
                python -m periscope.packs lora cloud providers
                python -m periscope.packs lora cloud login PROVIDER
                python -m periscope.packs lora cloud plan RECIPE --provider P [--flavor F] [--gpus N] [--host H ...]
                python -m periscope.packs lora cloud submit RECIPE --provider P --i-understand-this-uploads-my-data [--allow-private-data]
                python -m periscope.packs lora cloud status|logs|fetch|cancel|forget JOB
                python -m periscope.packs lora cloud list
                ```
                `JOB` is the job's id (`<provider>-<job id>`, from `lora cloud list` or the
                submit's `id`) or its record's path. `--option KEY=VALUE` passes other provider
                settings (e.g. `max_price_usd=25`); over HTTP they go in `options`, and an SSH
                box is `options: {host, user, port}`.

                Providers: `hf-jobs` (Hugging Face Jobs: `HF_TOKEN`, a private dataset repo per
                job), `together` (`TOGETHER_API_KEY`), `fireworks` (`FIREWORKS_API_KEY` and
                `FIREWORKS_ACCOUNT_ID`; if it won't hand the weights out, the variant stays hosted
                there), `ssh` (any GPU machine; your SSH key, nothing saved in Periscope).
                GLM-5.3-Flash needs about 768 GB of GPU memory (one 8x H200 or 8x B200 box, or
                hf-jobs `h200x8`); Together and Fireworks list GLM-5.3, not GLM-5.3-Flash, so
                their GLM plans refuse. A 16-bit LoRA of Qwen4 needs about 134 GB (all ~56B
                parameters, the PLE table included, x 2 bytes x 1.2): one H200 141GB holds it with
                under 5% to spare, so hf-jobs picks a 2-GPU flavor; with `ple_offload: true` (the
                trainer keeps the PLE table off the GPU) about 84 GB. On the Spark, train Qwen4
                with route `gguf` instead: nothing leaves.

                Consent: the plan's `consent` block names the provider, every file with its
                sha256, where each goes and how long it stays, and `consent.text` says it in one
                sentence. Submit needs that block back with `uploads_ok: true` and the same
                options (a changed plan is refused: "Nothing was sent"); text from books the user
                owns (`consent.private_data`) also needs `private_data_ok: true`, a second,
                separate yes. `data/manifest.json`, `data/heldout.json`, `data/dropped.jsonl` and
                `recipe.json` never leave. Every upload is written to `<recipe>/cloud/uploads.json`
                first. Keys are read from the environment, then `%USERPROFILE%\.periscope\credentials.json`,
                and are scrubbed from every plan, record and log. Implemented from
                the services' docs and tested against stand-ins; not yet run against the real
                services.

                ## What's in a pack folder

                `%USERPROFILE%\KnowledgePacks\<slug>\`:
                - `pack.json`: name, version, licence. Book packs say `personal-copy`.
                - `facts.jsonl`: one fact per line, with status proposed/confirmed/rejected and
                  its source (chat, pdf, book, doc, godot).
                - `behaviours.jsonl`: how to answer, as accepted answers (and rejected ones).
                  Godot-checked ones carry a `godot` field.
                - `samples.jsonl`: code samples from books, with Godot's verdict.
                - `tests/probes.jsonl`: held-out test questions.
                - `scorecards/`: every score, with the verdict.
                - `compiled/<model fingerprint>/...`: what was trained for one exact model file.

                ## Which models can do what

                `POST /variants/inspect {model_path}` is the answer for a file; this is the outline.

                | Model | Trained by Periscope on this PC | Private LoRA on other machines | Retrieval (Vision chats) |
                |---|---|---|---|
                | Qwen 3.5, Gemma 3, Granite MoE (GGUF) | yes: into the weights, a new GGUF | not needed | yes |
                | Qwen4 35B-A3B (`qwen4exp`) | yes, as an adapter (`local-lora`), with a Periscope newer than 0.2.0 | on the Spark with Unsloth on its GGUF (route `gguf`), or a 16-bit LoRA on rented GPUs; not yet run on Qwen4 | yes |
                | GLM-5.3-Flash (320B / 18B active) | yes, as an adapter (`local-lora`), read from the drive when it is larger than the memory; the plan says how long | rented GPUs, then merge + EXL3 on the Spark; not yet run on GLM | yes |
                | Any other GGUF | ask `/variants/inspect`: newer Periscopes open most of what llama.cpp runs | no ready-made route | yes |
                | A model behind an API | no: there is no file to open | no | yes |
                """",
        },
    };
}
