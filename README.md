<p align="center">
  <img src="assets/logo-256.png" alt="Vision for Windows" width="112" />
</p>

<h1 align="center">Vision for Windows</h1>

<p align="center">
  A native Windows coding agent that <em>is</em> the harness. It runs the tool loop itself and talks
  straight to an OpenAI-compatible model server — a DGX Spark or Strix Halo on your LAN, a local
  Ollama or LM Studio, a GLM, Kimi, DeepSeek, Qwen or OpenAI plan, Claude on the Anthropic API,
  Amazon Bedrock, or your organization's Guardian. No Node, no sidecar process, no web view.
</p>

<p align="center">
  <img src="assets/screenshots/turn-and-tasks-dark.png" width="920"
       alt="Vision working through a goal: the turn card in Execution with its runtime against the estimate, the task list's Now card with each step's subagent and model, and two prompts queued behind it" />
</p>

---

This is the Windows edition of [Vision for macOS](https://github.com/phastings503cm/vision-mac), written in C#
(.NET 10, WPF). The agent engine, tools, permission model, skills, plugins and conversation format
match the macOS app; the shell, terminal, paths, secrets and installer are Windows-native.

Vision was previously called DSH: installing Vision upgrades DSH in place and keeps your chats, settings and
keys, and a project's `.dsh` folder and `DSH.md` keep working.

```
you → Vision.Core.Engine → OpenAI-compatible /chat/completions → tool calls → files & shell → you
```

## Screenshots

| | |
|---|---|
| ![The finished turn: Completed with results, how long it took against the estimate, and the evidence](assets/screenshots/turn-results-light.png) | ![Code mode with the chat as the main view: the project's status bar and the Files, Editor, Terminal and Chat only switches](assets/screenshots/code-mode-dark.png) |
| A finished turn: how it ended, how long against the estimate, the evidence | Code mode: the chat is the main view; files, editor and terminal switch on and off |
| ![Prompts: every prompt the chat sent, how each ended, and one selected with its evidence](assets/screenshots/prompts-light.png) | ![Background activity: each agent and subagent, what it was given and the model it runs on](assets/screenshots/background-activity-light.png) |
| Prompts: every prompt sent, and what came of it | Background activity: who is working on what, on which model |
| ![Attachments read by Vision: a PDF, Markdown, a Word file, a scan and a 10,214-line paste, each saying how it is sent](assets/screenshots/attachments-dark.png) | ![The chat's model menu: this chat's model, the primary, and Make this the primary](assets/screenshots/model-menu-dark.png) |
| Attachments: read by Vision, each chip says how it goes to the model | Each chat has its own model |
| ![Settings, Guardian: signed in, the organization, limits and Guardian's models](assets/screenshots/guardian-light.png) | ![Guardian's refusal as a dialog: what is missing and who can turn it on](assets/screenshots/guardian-refusal-dark.png) |
| Guardian: one sign-in for models, limits, prompts, skills and chats | When Guardian says no, Vision says why |
| ![The machine-in-use glow around the screen and its label: which chat has the mouse, one waiting, Ctrl+Alt+. stops](assets/screenshots/machine-glow-dark.png) | ![Settings, Import & Export: OpenClaw on this PC in and out](assets/screenshots/import-export-light.png) |
| Computer use: the glow, and one real mouse shared in turn | Import & Export with OpenClaw on this PC |
| ![Checking a Z.ai key: it is a GLM Coding Plan key on the wrong endpoint, with Switch to Coding Plan](assets/screenshots/zai-check-light.png) | ![The setup wizard's first page](assets/screenshots/setup-wizard-light.png) |
| Z.ai (GLM): a key on the wrong endpoint is found and switched | Setting up: a Spark Swapper code, a plan, Z.ai, a DGX Spark from scratch, Bedrock or Guardian |
| ![Settings, AI Models: a DGX Spark as the private primary and Amazon Bedrock](assets/screenshots/ai-models-dark.png) | ![Settings, Model servers: a DGX Spark serving one model while it installs another](assets/screenshots/model-servers-light.png) |
| AI Models: primary, subagents, backups and private routes | Model servers: what each Spark Swapper box serves and can install |
| ![The credentials vault](assets/screenshots/credentials-vault-dark.png) | ![The Amazon Bedrock guide's first page](assets/screenshots/bedrock-guide-light.png) |
| The credentials vault: the agent writes `{{vault:NAME}}` and never sees the value | The Amazon Bedrock guide: sign-in, model access and terms, step by step |

These are taken by CI from the app's own self-test (`Vision.exe --self-test`, see
[Build from source](#build-from-source)) against a demo project, in light and dark; no model server is involved.

## Download

Every push to the default branch builds, tests and publishes a release. Get the latest from
**[Releases](https://github.com/phastings503cm/vision-windows/releases/latest)**:

| | Installer | Portable |
|---|---|---|
| **Windows x64** (most PCs) | `Vision-<version>-win-x64-setup.exe` | `Vision-<version>-win-x64-portable.zip` |
| **Windows on ARM** | `Vision-<version>-win-arm64-setup.exe` | `Vision-<version>-win-arm64-portable.zip` |

- **Installer** — no administrator rights needed (installs for your user under
  `%LOCALAPPDATA%\Programs\Vision`), adds a Start menu entry, and optionally **Open with Vision** on the
  folder right-click menu. Uninstall from *Settings › Apps*; your chats and settings stay.
- **Portable** — unzip anywhere and run `Vision\Vision.exe`. Put an empty file named `portable` next to
  `Vision.exe` to keep settings and chats in a `data` folder beside it instead of `%APPDATA%\Vision`. To upgrade a
  portable copy made under the app's former name, unzip Vision next to its folder (not into it) and add the
  `portable` file: the first start copies the old copy's data and leaves the old copy as it was.

Requires Windows 10 1809 or later, or Windows 11. Builds are self-contained (no .NET install
needed). They aren't code-signed yet, so SmartScreen may show *Windows protected your PC* — choose
**More info → Run anyway**. `SHA256SUMS.txt` in each release lists the checksums.

Vision checks for a newer release on startup (Settings › General › Check for updates) and offers a
download link; it never installs anything on its own.

## First run

The setup wizard runs on first launch and any time from **Settings › General › Run Again…** or
**Help › Run Setup Wizard…**. Eight steps: pick a backend, enter its address (and key, if your server
wants one), test the connection, choose a model, set the context window and default thinking level,
pin a permission preset, and optionally open a project folder.

| Backend | Address | Notes |
|---|---|---|
| Spark Swapper (DGX Spark or Strix Halo) | a connection code | **My Spark Swapper** — see *Connecting a Spark Swapper* |
| Z.ai GLM, Kimi, Qwen, OpenAI, DeepSeek, Anthropic plans | hosted | **A subscription or API plan** (Kimi Code, DeepSeek and the Anthropic API also have their own cards) — see *Subscription plans* |
| DGX Spark / vLLM / SGLang / llama.cpp | `http://<host>:<port>/v1` | Port `8002` on a Spark set up with the guide |
| Ollama | `http://127.0.0.1:11434/v1` | Start the Ollama app or `ollama serve` |
| LM Studio | `http://127.0.0.1:1234/v1` | Developer › Start Server |
| OpenAI, OpenRouter | hosted | API key required |
| Amazon Bedrock | `https://bedrock-runtime.<region>.amazonaws.com` | Set up by its own guide — see below |

API keys are stored in **Windows Credential Manager**, never in the settings file. If a server on
another machine can't be reached, check it's bound to `0.0.0.0` rather than `127.0.0.1`, and that the
Windows firewall (on either machine) isn't in the way.

An agent needs a model that can call tools. Qwen3, Qwen2.5-Coder, and DeepSeek-V3-class models work
well; very small models struggle. Models without native function calling still work: tool calls
written as XML in plain text are recovered and run.

**Find Servers on My Network** on the connection step scans this PC and your network (each /24 your
PC is on, up to 1,024 hosts) for vLLM, SGLang, llama.cpp, Ollama, LM Studio and DGX Sparks, and fills
in the address of the one you pick.

## Connecting a Spark Swapper

[Spark Swapper](https://github.com/gnubyte/DGX-Spark-Swapper) 2.0 runs on a DGX Spark or an AMD Strix
Halo box, and gives out *connection codes*: on its page (`https://<box>:8999`) choose **Connect**, then
**Connect Vision**, and copy the code. In Vision choose **My Spark Swapper (DGX Spark or Strix Halo)** on the
wizard's first page — or **Settings › Model servers › Add with a connection code…**, or **Settings › AI
Models › Add › Spark Swapper (connection code)…** — and paste it:

1. **Check it** — Vision connects with the code's certificate fingerprint pinned (the box must show exactly
   that certificate) and says what the box is serving.
2. **Pick the model** — the box's models with their context and speed (*27 tok/s measured here*,
   *~58 tok/s*, or an estimate). A model the box doesn't have yet is marked *Not installed* with its
   download size and time; **Install on <box>** installs it, Vision follows the install, and then offers to
   start it. Picking another installed model offers to switch the box now (or keep what it serves).
3. **How should Vision use it?** — primary, subagent or backup (see *AI Models*), and private: it's your own
   hardware.
4. **Save and say hello** — the model route (`https://<box>:11443/v1` with the certificate pinned) and the
   box itself, for switching models. The app token and the model's key go to Windows Credential Manager,
   never the settings file.

A Swapper older than 2.0 has no connection codes: **Connect with an address and login instead** takes its
address (a bare host name or IP is fine), username and password. A 2.0 Swapper trades that login for an
app token labelled *Vision on <this PC>*, so the password isn't kept.

**Settings › Model servers** lists every box — DGX Spark or Strix Halo, online or not, what it serves and
its context, the Swapper version — with **Open its web page**, **Rename** and **Remove**, and each box's
models with **Switch**, or **Install on <box>** for one it doesn't have yet. The model menu under the
composer has a section per box (models that aren't installed are greyed out); picking a model asks that
box to switch, and every route at that box's address follows the new model. `/swap` lists every box's
models; `/swap <model>` switches the box behind the primary model, and `/swap <box> <model>` picks the box
by name. A Swapper that was reset, or that revoked Vision's token, is reported as such, with a button to
paste a fresh code. A Spark set up in an earlier version (one *Settings › DGX Spark* page) moves over by
itself, password and all.

## Setting up a DGX Spark

On the wizard's first page, **I have a DGX Spark — walk me through everything (beginner)** starts a
guide with a picture for every step, written for people who have never opened a terminal. It can be
closed at any point and picks up where you left off.

1. **What you need**, then **brand new or start fresh**. A new Spark ships with DGX OS: the guide
   walks through cables (power last), the Quick Start card's hotspot sticker, joining that Wi-Fi, the
   setup page (username, password, home Wi-Fi) and the ~10-minute update, while it watches your
   network for the Spark to come back. *Start fresh* makes NVIDIA's recovery USB stick for you: pick
   the recovery archive you downloaded from NVIDIA (`.tar.gz`, `.zip` or an unpacked folder) and a USB
   stick; Vision checks the files fit FAT32, asks Windows for permission (a small elevated helper,
   `Vision.exe --write-recovery-usb`, does the erasing — only USB disks between 8 and 256 GB that don't
   hold Windows are offered, and the disk is re-checked right before it is wiped), writes the
   known-good layout (MBR, one active FAT32 partition ≤ 31 GB labelled `BOOTME`,
   `EFI\BOOT\recovery.txt`) and shows how to boot from it.
2. **Find your Spark** — a network scan shows friendly cards ("DGX Spark at 192.168.1.42 —
   spark-3f2a"); an address can also be typed in.
3. **Install Spark Swapper** — Vision signs in over SSH with the account from the Spark's setup page
   (the host key is trusted on first use and remembered in `known_hosts.json`), runs
   [Spark Swapper](https://github.com/gnubyte/DGX-Spark-Swapper)'s one-line installer in a terminal,
   answers `sudo`'s password prompt itself (never shown or saved), and adds an nginx HTTPS front for
   the model API on port 11443 if there isn't one (Spark Swapper 2.0 writes its own, which Vision leaves
   alone).
4. **The padlock warning** — what a self-signed certificate is, why browsers say *Your connection
   isn't private*, why that's fine for your own Spark, and its fingerprint (checked against the
   certificate file on the Spark over SSH). Vision pins it; optionally Windows trusts it too.
5. **Your Swapper login** — creates Spark Swapper's admin account right away (the first visitor
   becomes admin).
6. **Get a model running** — the Swapper's models with their context and speed; one that isn't
   installed yet shows its download size and time, and **Install and start** installs it through the
   Swapper (following the Spark's log) before starting it.
7. **Connect Vision** — fetches the model's API key, saves the route
   `https://<spark>:11443/v1` with the certificate pinned, adds the Spark to Settings › Model servers
   (so `/swap` works) — with an app token from Spark Swapper 2.0 in place of your Swapper password —
   and says hello.

Later: manage the Spark at `https://<spark>:8999` or in Settings › Model servers; switch models with
`/swap`. Update Spark Swapper by running the guide again (*It's already set up* → *Reinstall or
update*); reset a forgotten Swapper login on the Spark with `sudo spark-swapper-reset-login`. Spark
Swapper logs: `journalctl -u spark-swapper -f` on the Spark.

The guide's pictures are drawn by `src/Vision.App/Assets/Guide/make_art.py`; the Spark Swapper
screenshots in them are from its repository (MIT, see `SWAPPER-SCREENSHOTS-LICENSE.txt` there).

## AI Models: primary, subagents and backups

**Settings › AI Models** lists every model route, each with an **On** switch and its roles:

- **Primary** (exactly one) is the model new chats start with (each chat can pick its own, which leads that chat).
- **Subagent** — chats on other models can hand it side tasks (below). Any route can be one — the primary,
  Amazon Bedrock, a plan, Guardian's models, Claude Code.
- **Backup** — *use if the primary fails*. When the primary doesn't answer a turn before saying anything
  (no connection, a timeout, 401/403, 404, 408, 429 or a server error), the same request goes to each
  backup in turn, and the chat says *Spark didn't answer (HTTP 503), so this turn ran on Kimi Code.*
  A turn is never switched halfway through; if every backup fails too, the usual outage retries take
  over. Subagents don't use backups — the fleet moves their tasks itself.
- **Private** (the lock) — the model may see sensitive data; every other model gets it masked (see
  *Sensitive data*). A route is private by default only when its address is on your own network:
  `localhost`, a private, link-local or Tailscale (100.64.0.0/10) address, a single-label host name, or
  a name ending in `.local`, `.lan`, `.home`, `.home.arpa`, `.internal` or `.ts.net`. Everything else —
  Bedrock and every plan included — is not private unless you switch it on.

A route that is off is never used and stays in the list, greyed; the primary can't be switched off
until another route is primary. **Add** offers a Spark Swapper (connection code), a subscription plan,
Kimi Code (Plus, Pro, Max or Ultra), the Kimi Platform (pay-as-you-go), DeepSeek, the Anthropic API (key), Fireworks AI,
DigitalOcean, Amazon Bedrock, or any other OpenAI-compatible server; **Test All** checks every route that is on and shows the
result as a dot beside it. **Duplicate** (the copy button on a row, or right-click it) copies a route — server, headers, model,
context window, thinking, privacy, certificate and plan terms — as "NAME copy", switched on with no role and with its own copy of
the API key in Credential Manager, and opens the copy in the editor to change its model or anything else. The model menu under the composer
groups routes the same way (Primary, Subagents, Backups, Other), with a lock or a shield beside each, and —
while you are signed in to Guardian — Guardian's models under **Guardian** (see *Guardian*).

**Each chat has its own model.** Picking a model in the menu under the composer changes that chat only
(it is stored with the conversation): two projects open side by side can run on two different servers
at once. A new chat starts with what its project's chats last chose, else the primary — the primary is
what new chats and projects start with, and leads nothing else. Everything a chat does — its turns,
retries, `/goal`, its task list, compaction, its subagents when no subagent server is free — uses that
chat's model. The thinking menu offers only the levels the chat's model takes (GLM-5.3: Low,
High, Max; Kimi K3.1 Pro: Low, High, Max — it always thinks, and Vision never asks it not to; Kimi K2.6: Off, On;
Kimi K2.7 Code: none — it always thinks).

When a server refuses a setting it doesn't take ("invalid temperature: only 1 is allowed for this
model"), Vision leaves that setting out, tries once more, remembers it for that server and model
(`request-adaptations.json` in the data folder), and says so in one line in the chat instead of failing.
Only optional settings are ever left out this way (temperature, thinking, max_tokens and the like): a
refusal that points at the messages, the tools or the model is reported as it is, and a lesson of that kind
saved by an earlier build is dropped when the file is read.

### Subagent servers: each chat's model leads its own pool

Tick **Subagent** on any route in **Settings › AI Models** — a second DGX Spark, Amazon Bedrock, a
subscription plan, the Anthropic API, Claude Code — or, signed in to Guardian, on one of Guardian's models
(the **Guardian** group under the routes, or *Use for subagents* in Settings › Guardian; nothing is saved
as a route). **Each chat's own model is the primary for its subagents**: its *pool* is every route ticked
"Subagent" except the chat's own machine, one route per machine (a Spark serves one model at a time; the
row says *· the same machine as Spark 1: a chat uses only the first of them*), without Guardian while
signed out, without what a Sensitive chat may not use, and without plans for interactive use only while
the chat works unattended (its task list, a `/goal`). So a chat on Spark B can hand work to Spark A, and a
chat on Spark A to Spark B. The setting *When those are all busy, let subagents use the chat's own model
too* decides whether the chat's model takes overflow.

**The primary picks.** The `agent` tool's description lists the chat's subagent servers, one line each, so
the model can choose:

```
- dgx-spark: OpenAI-compatible server · qwen3-coder-30b · 256K context · private · local · fast · 2 at a time
- bedrock: Amazon Bedrock · claude-sonnet-5-5 · 1M context · private · api · images · 4 at a time
- claude-code-sonnet: Claude Code · sonnet · 200K context · not private · subscription · standard · runs its own agent in this chat's folder · 2 at a time
- primary: this chat's own model (qwen3.8 on Spark A) · used when the others are busy
```

`agent` and `delegate` take an optional `server` (an id from that list, or `primary`; for `delegate`, per
task or for every task). Without one, the least busy server runs the task. A chosen server that is busy is
waited for up to 2 minutes; after that — or if it isn't answering, isn't private for a sensitive task, or
is for interactive use only — another server runs it and the result says *Ran on bedrock instead of
dgx-spark: dgx-spark stayed busy for 2 minutes.* A name that isn't in the chat's pool is an error before
anything runs (with why, when it is an enlisted route this chat can't use). How busy each server is comes
back with every `agent`, `delegate` and `agent_status` result, never in the description, so the prompt
cache holds. The activity menu, the plan's step chips and `/agents` show where each task went and why:
*picked by the primary*, *set by its agent type* (an agent file's `server:`), *least busy* or *fallback*.

**Claude Code** as a subagent server works each task as one `claude -p` job in the chat's folder (its scratch
folder without a project), on your Claude plan, with the chat's permissions (*Plan only* for a read-only
agent type), no session saved and the agent type's step budget; its last message and the list of tool calls
it made come back as the report. Stopping the task stops the CLI. It is never private, so it never takes a
sensitive task and is never in a Sensitive chat's pool; a usage limit keeps tasks off it until the limit
resets (else 15 minutes). A chat that runs *on* Claude Code uses Claude Code's own subagents. **Guardian's
models** use your live sign-in (billed to your organisation's Guardian account) and, like Amazon Bedrock in
your AWS account, count as private for sensitive tasks.

A server that stops answering is skipped for a minute and its task moves to another server (told, if the
task had already changed things, to look before repeating a step), so one Spark going down doesn't lose a
job; with a single server, a subagent waits out an outage as long as the main agent does. Each server is
asked which model it is serving right now, so a Spark that swapped models is still used correctly.

*Changed in this release:* a route that is the primary **and** ticked "Subagent" now also serves chats on
other models (before, that tick did nothing); Guardian's models and Claude Code can be enlisted; the main
agent's system prompt no longer lists the servers (the `agent` tool does).

The main agent is told which servers are private. Servers that aren't private must not receive
sensitive data: the agent describes their tasks in general terms, and sets `sensitive: true` on `agent`
or `delegate` when a task needs the real details — that task then runs only on a private server (your own
hardware, Guardian, Bedrock in your account; the chat's own model when it is private and may take
subagents); with none free, the agent is told to do it itself or rewrite the task without them.

### Sensitive data

**Mask sensitive data before sending it to models that aren't private** (on by default, in **Settings ›
AI Models › Sensitive data**). Before a request leaves this PC for a model that isn't private, Vision
replaces sensitive values with placeholders such as `⟦EMAIL_1⟧` — in the system prompt, every message,
tool results, earlier tool calls and text attachments — and tells the model to use them as written. What
comes back has the real values put back before you, the tools or the transcript see it, so the model can
still work with them; nothing is stored. The same value keeps its placeholder from turn to turn, and once a
value has been recognised anywhere in the conversation, every other place it turns up is masked too — in a
reply, a command or a tool's output, even run together with other text (`-phunter22x`).

- **What is masked** — each a switch: secrets and keys (private keys, AWS, GitHub, OpenAI, Anthropic,
  Slack, Google, Stripe and Spark Swapper keys, JWTs, bearer tokens, passwords in URLs, `password = …` and
  `"password": "…"` settings and `.env` lines — a bare value only when it looks like one, so code such as
  `let token: String` or `password = user_password` is left alone), email addresses, phone numbers, ID and
  card numbers (US SSNs, IBANs that pass their check, and card numbers that pass the Luhn check and start
  like a real card network's), IP addresses (off by default), and **custom terms**: one per line — client
  names, project code names — matched without regard to case on whole words, or a regular expression
  after `re:` (they are saved encrypted for your Windows account, not in plain text). Values in the
  Credentials Vault are always masked, even with the switch off.
- **Try it** shows exactly what a model that isn't private would receive for the text you type.
- A reply whose request had anything masked carries a small shield: *Masked 2 emails and 1 key before
  sending to Kimi Code* (hover for the categories — never the values).
- Attachments are checked as the text that is sent: what Vision read out of a PDF, an Office file or (with
  OCR) a picture, as well as text files whatever they were saved as (UTF-8, UTF-16, Windows "ANSI"). Only
  bytes that really go as they are can't be: a picture to a model that takes images, a PDF document to
  Bedrock. The first time a chat sends one to a model that isn't private it says so, and the shield's chip
  counts them as not checked.
- A Bedrock turn's saved reasoning, which Claude sees again word for word, isn't sent back if it holds a
  sensitive value (a turn made while the route was private, say).

## Subscription plans

**A subscription or API plan — GLM, Kimi, Qwen, OpenAI, DeepSeek, Anthropic** (Fireworks AI and DigitalOcean too) on the wizard's first page, or
**Settings › AI Models › Add › Subscription plan…**, walks through connecting one:

| Plan | Notes |
|---|---|
| Z.ai (GLM) | One provider, four endpoints: Coding Plan, General API, and both in China (BigModel). A Coding Plan key works only on the Coding Plan endpoint; if a key is on the wrong one, the check says which endpoint it belongs to and switches with one click. GLM-5.3 always thinks; Vision never asks it not to. Also in **Settings › AI Models › Add › Z.ai (GLM)…**, with an endpoint picker and a **Test** button. |
| Kimi Code — Plus, Pro, Max or Ultra membership, and the Kimi Platform pay-as-you-go API (formerly Moonshot) | Overseas or China. Every Kimi membership includes Kimi Code with the same key and address; the guide asks which one you have — Plus ($19 a month), Pro ($39, 2× Plus's agent credits), Max ($99, 5×) or Ultra ($199, 10×) — and offers only the models it includes: K3.1 Pro (`k3.1-pro`; 1M context from Pro up, 262,144 on Plus) and K2.8 Preview (`kimi-for-coding`) on every tier, and the HighSpeed models (`k3.1-pro-highspeed`, `kimi-for-coding-highspeed`) from Pro. The membership is remembered on the route, so running the guide again (for a new key, say) starts on it. Kimi retires K3 (`k3`, `k3-256k`) on Kimi Code on 18 December 2026: Vision moves saved routes on it to `k3.1-pro` once — key, chats and window kept — and says so. The Kimi Platform (`api.moonshot.ai`, keys at platform.kimi.ai) is billed per token: `kimi-k3.1-pro` (recommended) and `kimi-k3`. Vision tells Kimi who is calling (`Vision/<version> (Windows)`) and never poses as another tool; if Kimi refuses that, the guide suggests the Kimi Platform. Also **Add › Kimi Code (Plus, Pro, Max or Ultra)…** and **Add › Kimi Platform (pay-as-you-go)…**. |
| OpenAI API | A ChatGPT Plus or Pro subscription doesn't include API access — the API is billed separately. |
| Qwen — Alibaba Cloud Coding Plan, and Model Studio pay-as-you-go | International or China. Coding Plan keys start with `sk-sp-`. |
| DeepSeek API | `deepseek-v4-pro` (V4 Pro, 1M context, up to 384K output, text) and `deepseek-flash` (V4.1 Flash, 1M, up to 384K output, reads images; it also answers the retired `deepseek-v4-flash` names). DeepSeek has no subscription or coding plan: the API is pay-as-you-go from a prepaid balance (per million tokens at peak, Flash $0.30 in / $1.20 out, V4 Pro $1.32 in / $3.96 out; off-peak costs half). Fireworks AI and DigitalOcean also serve DeepSeek models per token. Also its own card on the wizard's first page and **Add › DeepSeek…**. |
| Anthropic API (Claude, with an API key) | `claude-opus-5-5` (recommended), `claude-fable-5-1`, `claude-sonnet-5-5`, `claude-haiku-5-5` — what the key's `/v1/models` lists. Also its own card and **Add › Anthropic API (key)…**. |
| Fireworks AI — pay-as-you-go API | Open models on serverless inference, billed per token (keys usually start `fw_`): Kimi K3.1 Pro (recommended, 1M, reads images), GLM-5.3, GLM-5.3 Flash, Kimi K3, gpt-oss-120b — or whatever chat models its `/models` lists today (Fireworks retires serverless models from time to time). Also **Add › Fireworks AI…**. |
| DigitalOcean — Gradient AI serverless inference | Open models and hosted OpenAI and Anthropic models through one endpoint, billed per token, with a model access key (`sk-do-…`) that can be limited to some models; `/models` lists the ones it may use. Also **Add › DigitalOcean…**. |

Pick the plan and region; the guide shows where to get the key, step by step (with a button to open
the page), checks the key you paste — saying what's wrong when it isn't accepted: the wrong region or
endpoint, a plan that doesn't allow this app, a usage limit — lets you pick the model (the
recommended one first), asks how Vision should use it (primary, subagent, backup, or just add it), saves
the route and says hello through it. The key goes to Windows Credential Manager. Plans are online
services, so they aren't private: Vision masks sensitive data before sending (*Sensitive data*, above).

Alibaba allows the Qwen Coding Plan only for interactive use, so its route is marked **Interactive use
only (plan terms)** (a switch in the route editor, for any route): while it is a chat's model, that chat's
task list won't start (or stops before its next task) and a `/goal` doesn't carry on by itself — pick
another model for the chat for unattended work — and unattended work never falls back to it as a backup or
sends subagents to it. Chats, the subagents they start, and prompts you queue with *Add to tasks* are fine.

- **DeepSeek.** The thinking menu maps to DeepSeek's switch and effort: *Off* sends
  `thinking: {"type": "disabled"}`, *Low* / *High* / *Max* send `"enabled"` with `reasoning_effort` `low` / `high` /
  `max` (*Medium* is `high`, as DeepSeek maps it). With tools, every earlier answer's reasoning goes back with the
  conversation, as DeepSeek requires; if DeepSeek still asks for reasoning a chat no longer has, that one turn runs
  without thinking and the chat says so. A key it refuses, an empty balance (402) and its rate limit are said in plain
  words, and only the last is retried. DeepSeek's servers are in China — the route starts out not private, so the
  shield masks before sending.
- **Anthropic API (key)** talks to Claude on the Messages API directly: streaming, tools, images, PDFs (up to 20 MB of
  pictures and PDFs per request, the message being sent first — past that one goes as its text), extended thinking
  (adaptive with summaries; Opus 5.5's *Off* is its lowest effort, Sonnet 5.5's is `between_tools`), prompt caching
  (after the system prompt, the tools and the conversation) and Anthropic's server-side fallback (a declined request
  moves to the model Anthropic recommends, with a line saying so). A request Claude declines is said in Anthropic's
  words. A Claude Pro or Max subscription isn't an API key — the guide says so if you paste a subscription token.

## Using Amazon Bedrock

On the wizard's first page, **Use Amazon Bedrock with my AWS account (guided)** — or **Settings ›
AI Models › Add › Amazon Bedrock…** — starts a guide for people who have never used the AWS CLI. All it
needs is an AWS account you can sign in to on the website.

1. **The AWS CLI.** Vision looks for it and installs it if it's missing (or updates it if it's too old
   for the browser sign-in, which needs 2.32 or later): Amazon's per-user MSI, no administrator
   prompt, with its Authenticode signature checked (signer *Amazon Web Services, Inc.*) before it
   runs. If that's blocked, it can install for all users (Windows asks for permission) or with
   `winget`.
2. **Sign in.** Pick a Region, then **Sign in with my browser**: Vision runs `aws login` into its own
   profile, `vision-bedrock`, so profiles you already have are left alone. Your browser opens to the
   AWS sign-in page; Vision never sees your password. Signing in on a PC without a browser works too
   (the CLI's `--remote` mode: open the link elsewhere and paste the code back). Already set up with
   IAM Identity Center (SSO), keys or a role? Choose **Use a profile I already have** — Vision runs
   `aws sso login` for SSO profiles. The guide then shows the account you're signed in to.
3. **Pick a model.** The Region's chat models (Claude, Amazon Nova, Llama, Mistral, DeepSeek, …)
   with the best of each family first, using a cross-Region inference profile where the model needs
   one. Vision checks what each one needs before first use.
4. **Enable it** — only when needed; most models are ready immediately:
   - **Claude** needs Anthropic's one-time *use case* form per AWS account. Vision asks the same
     questions (company, website, industry, who will use it, what for) and submits it
     (`PutUseCaseForModelAccess`).
   - **Marketplace models** show their offer first — price per unit, licence (EULA) link, refund
     policy — and are enabled only after you tick *I accept* and press **Accept and enable**
     (`CreateFoundationModelAgreement`).
   - Then Vision waits for AWS to finish (usually seconds, up to 15 minutes for a new subscription).
   If your AWS identity isn't allowed to do something, the page says which permission is missing
   and has a ready-made IAM policy to copy for your administrator.
5. **Connect** — saves the route (profile, Region, model) and says hello through Bedrock.

Requests are signed with SigV4 using short-lived credentials the AWS CLI exports for the profile
(`aws configure export-credentials`), refreshed before they expire; nothing secret is stored in
Vision's settings. Chats use Bedrock's Converse API with streaming, tools, images, prompt caching for
Claude and Nova, and Claude's extended thinking. When the sign-in runs out, the banner offers **Sign
in to AWS…** (the browser opens, and your next message goes through); **Settings › AI Models** has
**Sign in again** and **Change…** (another model, Region or account) for each Bedrock route.

Need a **Bedrock API key** for another tool? The guide's last page can create one from your sign-in
(valid up to 12 hours) and save it in the Credentials Vault as `AWS_BEARER_TOKEN_BEDROCK`.

Costs are billed by AWS to your account (Amazon Bedrock, and AWS Marketplace for Marketplace models).
To remove Vision's sign-in: `aws logout --profile vision-bedrock`.

## Guardian

**Settings › Guardian** (or *My Guardian account* on the wizard's first page) signs Vision in to your
organization's [Guardian](https://guardian.503cm.com): with your email and password (and the authenticator
code, when your account has one), or **Sign in with your browser…** for Microsoft and other single sign-on
accounts — Guardian's page opens, you choose the organization, and Vision gets a sign-in you can revoke
there (*Profile › API keys › Connected apps*). The sign-in is kept in Windows Credential Manager. Signed in,
Vision gets whatever your Guardian role allows:

- **Guardian's models in every chat** — once signed in, the models Guardian offers you appear by themselves in
  every chat's model menu under **Guardian**, no button to press, charged to you within your organization's
  limits through Guardian's model proxy. Any chat can pick one like any other model (Guardian's context window and
  plan terms come with it). The list is read again on every sign-in, on an organization switch and every 15
  minutes, and kept for the next launch (without the token). Signing out takes them out of the menus; a chat that
  was on one keeps it and says *Sign in to Guardian to use this model.* — signing in again renews the token for
  every chat on them. **Use as my primary model** saves a Guardian route as the primary; *Use for subagents* lets
  chats on other models hand side tasks to the model without saving a route (see *Subagent servers*).
  The page shows each spend, token and request limit, what is left and when it resets.
- **Prompt history** — every prompt, task and `/goal` goes to your Guardian Prompt Notebook when it starts and
  again with how it ended. Guardian isn't private, so the copy that goes up is masked like a request to a model
  that isn't: the keys and passwords in your vault always, and — with the sensitive-data shield on — whatever it
  masks. **Send my prompts to the notebook** (Settings › Guardian) turns it off.
- **Skills, chats and projects** — take your account's skills, deposit yours, export chats and bring them back
  (Vision for macOS reads the same format), and upload the open project (files that hold keys, such as `.env`,
  are never sent).
- **Secrets** — the ones you marked *Usable in Vision* in Guardian, used for this session only and never
  saved on this PC (every use is recorded in Guardian).

When Guardian says no, Vision says why in a dialog — what is missing and who can grant it, or which limit was
reached and when it resets — never as a bare HTTP code.

## Claude Code (your Claude plan)

**Settings › Claude Code** (or *Claude Code — your Claude Pro or Max plan* on the wizard's first page) puts
chats on the official [Claude Code](https://code.claude.com) app on this PC, so a Pro or Max plan does the
work. Vision runs `claude` in headless mode (`claude -p`, stream-json both ways) and never touches its sign-in:
it checks with `claude --version` and `claude auth status` (which say *whether* it is signed in), shows the
install and `claude auth login` steps when it isn't, and Claude Code talks to Anthropic itself. **Add Claude
Code** puts *Claude Code · Opus*, *Sonnet* and *Haiku* in every chat's model menu; pick one for a chat and:

- each message is one Claude Code turn in the chat's project folder, carrying on the same Claude Code session
  (`--resume`) — a chat that moves onto it part-way, or whose session is gone, starts a new one with a recap of
  the chat so far. Its replies, thinking, tool calls, file changes, todo lists and plans show as rows and in the
  plan panel, each with its time;
- the chat's permission setting decides: *Workspace write* lets edits inside the project and commands that only
  read go ahead and asks you on the chat's card for the rest — including reading a file outside the project, or a
  command that names one in your home folder (`.ssh`, `.aws`); *Plan only* runs Claude Code in plan mode and shows
  its plan; *Full access* lets everything go ahead (a safety check Claude Code says needs a person still asks). A
  card whose answer can no longer reach Claude Code comes down by itself;
- the project's own Claude Code settings (its hooks, `.mcp.json` servers, `CLAUDE.md`) load only if you trusted the
  folder in Claude Code (run `claude` there once and accept its question) — headless, Claude Code would otherwise
  run a cloned repository's hooks without asking; the chat says when they are left out;
- with the sensitive-data shield on, what Vision hands Claude Code is masked — the recap of the chat so far, and
  secrets in your message — though not what Claude Code reads or runs itself;
- `/goal` (one Claude Code turn per round), the task list, run phases, time estimates and the Prompts timeline
  work as with any model; Stop interrupts Claude Code's turn; `/compact` compacts its session; closing Vision
  stops every `claude` it started;
- after each turn the chat says what it used: steps, tokens and Claude Code's own cost estimate — covered by
  your plan, unless Claude Code is set up with an API key (`ANTHROPIC_API_KEY`), which the chat then says it bills.

Vision's own one-off requests on it (a summary, a skill draft) go to Claude Code as a single request with
Vision's instructions and no tools; it is never a backup. Ticked **Subagent**, it takes other chats' side tasks, one
`claude -p` job each (see *Subagent servers*). **Sensitive chats can't use it** — it reads your files itself, so the
shield can't stand between them and Anthropic. Advanced: the `claude` path to use, and *Run Claude Code inside
WSL* for one installed in Linux.

## The window

**Chat** (Ctrl+1) — the transcript interleaves messages and tool calls in the order they happened,
each tool card expandable to its full output (a skill the agent uses shows as *Using the <name>
skill*). Every message — yours, the agent's, and the app's notices — shows the date and time it was sent
on this PC's clock, in your Windows date and time format (hover it for the full date and UTC offset).
Markdown renders with headings, code blocks (with copy), lists, quotes and tables. **Enter** sends,
**Shift+Enter** adds a line. **While the agent works the composer stays open**: Enter sends into the running turn and the
model reads it at its next step (the bubble says *Sent while working — read at the agent's next step*, then *Read by the
agent*); **Ctrl+Enter** puts what you typed on the chat's task list instead. **Ctrl+Up / Ctrl+Down** (or `Alt+Up`/`Alt+Down`)
walk the prompts sent before — this chat's first, then every other chat's, newest first, each text once — with a line saying
where you are; past the newest, what you were typing comes back, and typing over one keeps it. Drop files on the chat or paste an image (Ctrl+V) to attach it. Under the
composer: the chat's permission preset, the model menu (with switching on each Spark Swapper box),
thinking level, skills, and a live context gauge.

**Attachments** are read by Vision, not handed to the model server as files (which no self-hosted server
takes): text and code as they are, PDFs page by page, Word, PowerPoint, Excel, OpenDocument and Rich Text
from their contents, and pictures and scanned pages with Windows' own OCR where Windows has a language for
it. Each chip says what will be sent — *report.pdf · PDF · 42 pages · sent as text*, *sent as image*,
*sent as 3 page images*, *sent as text (OCR)* — and the sent message keeps those badges. A model that takes
images gets pictures (scaled to at most 2,048 px); one that doesn't gets their text, and a server that
turns a picture down is asked again with the text. Bedrock keeps a short PDF as a document. A file longer
than a quarter of the model's context window goes as a contents list and its first parts; the rest is saved
with the chat (`%APPDATA%\Vision\attachments`) and the model reads it with the `read_attachment` tool.
A paste of more than 400 lines or 20,000 characters becomes a *Pasted text · 10,214 lines · 412 KB*
attachment instead of text in the box (*View or edit*), and a very long message in an older
chat shows its first 40 lines, with *Show more* and *Show all* (in a window).

**Attachments sit above the prompt as cards**: a picture as a thumbnail (click to enlarge; right-click for *Copy Image*,
*Save Image As…* and *Open Image*), a file as a tile with its type (*PDF*, *DOCX*), its name and its size (right-click for
*Copy Path* and *Show in Explorer*); × on hover takes it off. Ctrl+V and the box's right-click *Paste* take pictures and
copied files. A prompt recalled into the box — Up in an empty box, Ctrl+Up / Ctrl+Down, the Prompts panel's *Add to
composer* — writes the pictures and files it carried as lines with their full paths
(`Attached image: C:\…\images\…\shot.png`, `Attached file: C:\…\plan.pdf`), a prompt added to the tasks with Ctrl+Enter
included. While a line is in the box it shows as a dashed card (× takes the line out), and sending the prompt attaches
each one still on disk again, so the model gets the picture as well as its path; one that is gone, over 25 MB or can't be
read goes as its line only — the card says so first, and the chat says why. A path on a network share isn't looked up
until the prompt is sent. A picture path typed into the prompt comes back once, not twice, and so does a picture recalled
from another chat.

**Linked files and folders** go by their path, not their contents: a dropped folder, files dropped with
**Alt** held, a file too large to attach, a paste of several full paths (Explorer's *Copy as path*) and
*Mention in Chat* in the code view. The composer and the sent message show each as a chip — a folder or file
icon and its name, the whole path in its tooltip (click it to reveal it in Explorer) — while the prompt
itself ends with each one's full absolute path (`@C:\src\app\`, one per line). So the model reads absolute
paths, and a prompt recalled as text (Up in an empty box, Copy, the Prompts panel, a task) shows them in full.

**The chat follows the latest output** until you scroll away yourself (the wheel, the scrollbar, a key,
dragging a selection past the edge), and picks it up again when you come back to the end or press **Jump to
latest** over the bottom of the chat. New output, pictures loading, a card or panel opening never pull you
down; opening a tool card near the end keeps it where it is. Runs of finished tool calls fold into one line
("Used 9 tools · Read ×4 · Edit ×3 · Run ×2") that opens to the cards — the running call and failed ones
stay in view — and one steady working row at the end says what the turn is doing and for how long.

**Long chats** are paged: a chat opens on its newest 50 messages and tool cards, with **Load earlier
messages · 1,950 earlier** above them — scrolling to the top loads the page before, and the message you
were reading stays where it was on screen. Far back in a chat (or after jumping to an old message), **Load
newer messages** and **Jump to latest** sit at the bottom; scrolling down brings the newer pages back. A
very long message — a 10,000-line paste, a huge tool output — shows its first lines and **Show more ·
10,174 more lines**; opened, anything past 800 lines is read in a box of its own height (the wheel scrolls
it, then the chat), so no single message can make the window slow or hard to scroll. **Ctrl+F** finds text
anywhere in the chat, loaded or not, and jumps to each match (Enter for older, Shift+Enter for newer).

**Copy** any message: hover it for its **Copy** button, right-click it for *Copy prompt* / *Copy reply*, or
click into it and press **Ctrl+C** with nothing selected. A prompt is copied whole, as you sent it (with the
text of a large paste it carried), even while the chat shows only its first lines; the button says *Copied*.

**Voice.** **Ctrl+Shift+Space** (Edit › Start Voice Input), or the microphone beside the composer's **+**, types what you
say into the prompt at the caret with Windows' own speech recognition: words appear as they are heard and are corrected in
place as they firm up. A bar above the prompt shows it listening and for how long; Ctrl+Shift+Space again, **Esc** or its
Stop button ends it. Settings › General › Voice can make it **send when you stop talking** (after a two-second pause), or
**send when you end with “send it”** (the words are left out; whatever is attached goes too, as Enter would — but not
“don't send it” or “I'll send it”). Windows' dictation is online: what you say is sent to **Microsoft's speech service**,
which the bar says while it listens, so voice input is off in Sensitive chats. It needs *Online speech recognition* on
and microphone access for desktop apps; when Windows refuses, the bar says which setting and opens it. Dictation stops
when its chat leaves the screen, and an edit while it listens keeps what's there and carries on at the caret; once it
ends, one Ctrl+Z takes the whole dictation out. (Vision for macOS uses ⇧⌘S; on Windows Ctrl+Shift+S is Save All.) The **Read aloud** speaker under a
reply speaks it with a Windows voice — code blocks, link addresses and markdown left out — and **Read replies aloud** speaks
each reply in the chat on screen when its turn ends. Ctrl+., sending a prompt or starting voice input stops it.

**Chats without a project** (File › New Chat Without a Project, Ctrl+Shift+N, or the chat button in the
sidebar — even while a folder is open) are regular conversations: the model is told no project folder
is needed and answers directly, using the web, your skills and long-term memory when they help. Your own
instruction files, skills and plugins apply; a project's don't. When something needs files or
commands, the chat works in a scratch folder of its own, `%APPDATA%\Vision\Chats\<chat id>` — made on
first use, treated by the permission preset like a project folder, and moved to the Recycle Bin when the
chat is deleted. Its task list runs in the chat too, so its tasks work in that folder. Its first screen
offers openers like *Explain something simply* or *Summarise a web page* (and your skills), with a link
to open a folder for code.

**Code** (Ctrl+2) — the chat is the main view, with a project status bar above it: the project, its
branch, what the agent is doing (the step it is on, waiting for permission or an answer, how far through
its plan) and the files it changed, and switches for **Files**, **Editor**, **Terminal** and **Chat only**
(Ctrl+Shift+F hides all three; again brings them back). Opening a file shows the editor in the centre with
the chat beside it; closing the last one gives the centre back to the chat (Ctrl+Shift+D toggles the
editor). The terminal runs under both.

- **File tree** — lazy, filterable (Ctrl+P), live-updating as the agent or a build writes files.
  Right-click to open, reveal in Explorer, rename, create, delete (to the Recycle Bin), open a
  terminal there, or mention the file in the chat (linked by its full path).
- **Editor** — tabbed, with syntax colours, line numbers, find/replace (Ctrl+F / Ctrl+H), and a
  remembered position per file. Files keep their line endings (CRLF or LF) and byte-order mark. When
  the agent rewrites a file you have open, a clean tab just follows it; a tab with unsaved edits
  shows **Reload from Disk** / **Keep Mine** instead of being overwritten.
- **Terminal** (Ctrl+\`) — real shells on ConPTY (PowerShell by default; Windows PowerShell, cmd,
  Git Bash or any command line in Settings), with colour, the alternate screen, and scrollback.
  Ctrl+Shift+C / Ctrl+Shift+V copy and paste; Ctrl+C copies when text is selected.

Open tabs, the terminal panel and which panes show are remembered per project. F1 lists the keyboard
shortcuts.

**Task Queue** (Ctrl+Shift+Q, or the list button in the top bar) — a panel on the right for work
that should happen unattended. **Credentials Vault** (Ctrl+Shift+K, or the key button) — the API
keys and passwords the agent may use. Both are described below.

**Plan** (Ctrl+Shift+P, or the checklist button at the top right, whose counter shows how many steps
are done) — a panel on the right that lays out what the agent is working through in the chat you're
looking at: what it is doing right now, the goal it is on, the steps of its plan ticked off as it
goes, a plan proposed in *Plan only* mode, and the subagents it has running and which model server each
is on. It reads the agent's `todo_write` list, or a plan written in a reply ("Here's my plan: 1. …
2. … 3. …"). It opens by itself the first time a chat makes a plan; a checkbox at the bottom turns that
off. While it is open, the plan card in the transcript shrinks to one line (*Plan updated — 3 of 7 done
· Show*), so the plan isn't shown twice.

**The turn card.** Every prompt runs *Planning → Execution → Validation → Results*, shown on a card under
the newest message: the phases (the one in progress pulses), the runtime against an estimate learned from
how long the same kind of work took before on this PC (and across your organization when you are signed in
to Guardian), the plan's draft while it is written, what the agent is doing step by step, and at the end
*Completed with results*, *Completed* or *Finished with issues*, how long it took against the estimate, and
the evidence: the checks it ran (*Ran dotnet test*), the files it changed, its closing summary. A `/goal`
or a task that says it is done while its own closing words report a failure is sent back to fix it and
check again — as often as it takes, unless two attempts in a row make no progress on the same failure.

**Prompts** (Ctrl+Shift+H, the history button in the top bar, or the *Prompts* tab beside *Tasks*) —
every prompt sent in the chat, newest first under day headings: how it ended, how long it took against its
estimate, attempts, the model and route it ran on, and its evidence. Search it; select one to **Copy** it,
**Add to composer** (quoted with how it ended), **Jump to it** in the transcript, or open its **Results**.
**All prompts** (Ctrl+Alt+H, or *Session › All Prompts…*) searches every chat on this PC; double-click one
to open it in its chat. Prompts sent before this version are filled in once from the chats' transcripts.

**Times, speed and changed files.** Every prompt and reply shows its local time (the full date, to the
second, on hover). A turn's last reply ends with a footer: the tokens the model wrote, how fast
(*tok/s*, timed from the first streamed token to the end of each reply, so tool time doesn't count), the
time to the first token and the turn's whole duration — *1,234 tokens · 48.2 tok/s · first token 0.8s ·
26.0s*, with *~* before a count the server didn't report and that was estimated. It is kept with the reply,
so a reopened chat shows it. Claude Code turns take the CLI's own token count, duration and time to the first
token, and their speed from its stream. **Changed files** (Ctrl+Shift+G, the page button in the top bar, or the
*Files* tab beside *Prompts*) lists every file the agent created, edited or deleted — for the latest
prompt or the whole chat — with an A/M/D badge and its +/− lines, from the turns' checkpoints (the running
turn is measured as it goes, without keeping copies). That covers the file tools, the files a shell command
names (`rm`, `mv`, `> out.txt`, `sed -i`, `Remove-Item`, `Set-Content`, `del`…) in any folder, every tracked
file a command changes in a git repository, and what Claude Code's own tools write. A rewind is yours, not
the agent's: it isn't listed, and the turn it put back drops out. Select a file for its diff — it keeps its
place while the agent works; double-click opens it in code mode (Explorer for a file outside the project or
deleted). (Vision for macOS uses ⇧⌘E; Ctrl+Shift+E is *Toggle Sidebar* here.)

**Background activity** (Ctrl+Shift+A, or the bolt in the top bar, which counts what is working) — what
every agent is doing, grouped by chat: each main agent, subagent, background agent and task list, what it
was given (the goal, the prompt, the plan step), the model and route it runs on and why there (*tried
first: Spark 2: didn't answer*), its status, time, tokens and current step, with **Log**, **Open its
chat** and **Stop**. **Stop all** is at the top and each model server's load at the bottom. The Plan panel
lists the subagents working each step (*↳ Write tests · qwen3-coder on Spark 2*): the step the `agent` (or
`delegate`) call names with `step` (its number in the plan or its text), else the open step whose words match
the subagent's task best — and none, rather than a wrong one, when two steps match it equally.

**Active Agents**, at the top of the sidebar in every mode, is everything working right now, with the count on
the button. Unfold it (it remembers) for the list, grouped: **Chats**, **Code Agents** (chats on Claude Code),
**Agent Threads**, **Task Lists & Automations**, and **Subagents & Background** — the subagents and background
agents any chat started, still listed after that chat's own turn ends. Each row has its title, the model (a
subagent's: the server it runs on), what it is doing (*Execution · Running grep*, *Waiting for your
permission*) and how long it has been at it. Click a row (or press Enter on it) to open its chat, switching to
Chat or Agent mode if it lives there; a subagent opens the chat that started it. The stop button (also on the
row's right-click menu) stops a chat's turn, a background agent on its own, or a task list (its task goes back in
line); a foreground subagent runs inside its chat's turn, so its stop stops that turn. **Stop All** is at the
bottom — folded, a stop beside the button — and asks first. The list reads what the chats already track and refreshes at most twice a second, so a
streaming answer doesn't redraw the sidebar on every token (`ActiveAgents` in the core, `ActiveAgentsRegistry`
in the app).

## Permissions

| Preset | What happens |
|---|---|
| **Workspace write** (default) | Reads anywhere. Writes inside the project run without asking; outside it, the agent asks. Shell commands that only read run; anything that looks like it changes something asks. |
| **Plan only** | Every write and every command asks, and the agent is told to research and return a plan. |
| **Full access** | Writes and runs without asking. For projects you'd hand the keys to. |

Each chat keeps the preset it was created with. The agent's commands run in the shell chosen in
**Settings › General › Agent shell** (PowerShell 7 when installed, otherwise Windows PowerShell), and
the agent is told which shell it is so it writes commands for it.

## Tools

The core tool set matches [Qwen Code](https://qwenlm.github.io/qwen-code-docs/en/developers/tools/introduction/)
name for name: `read_file`, `read_many_files`, `write_file`, `edit`, `list_directory`, `glob`,
`grep`, `run_shell_command`, `web_fetch`, `todo_write`, `exit_plan_mode`, and `agent` (a subagent for
a scoped task). On top of those:

- **Background subagents** — `agent` with `run_in_background: true` works while the main agent
  carries on (up to four at once). `agent_status` checks on them or waits for one, `agent_stop` ends
  one. When they finish, the main agent is told automatically; an idle chat picks the work back up
  by itself. A bar above the composer shows what is running, with a stop button.
- **Long-running programs** — `process_start`, `process_read`, `process_write`, `process_stop`,
  `process_list`: dev servers, game engines, REPLs and watchers run in a pseudo console and keep
  running between tool calls. The agent reads their output (optionally waiting for a line to appear),
  types into them, and stops them with Ctrl+C, then the whole process tree. They end with the app.
- **Seeing and using the PC** — `screenshot`, `list_windows`, `screen_watch`, `ui_tree`,
  `inspect_process`, `view_image`, `mouse`, `keyboard`, `focus_app`, for testing what the agent
  built. Each chat asks before the first look and the first click (full-access chats don't). Typing
  into terminals, the Run box, Explorer or Task Manager is always refused. Switch them off in
  **Settings › General › Computer use**.
  - **Your mouse stays yours.** Clicks and typing go to the app in the background where they can —
    UI Automation on the button, check box, list item or field, or messages to a standard Win32
    control — so the cursor doesn't move, the app doesn't have to be in front, and several chats can
    work at once. Only what needs the real mouse or keyboard (games, drags, right-clicks, shortcuts)
    uses them: one chat at a time (the others say "Waiting for the mouse"), never while you are using
    them, and the cursor goes back where you left it — and so does the window you had in front.
    **Keep each chat to the apps it started** (same page) limits a chat's input to programs it launched.
  - **Each chat's input goes to its own window.** A chat that took a screenshot of a window (or read
    its tree, or named it) clicks into *that* window by coordinates, even where your window or another
    chat's app covers the point, and a point outside it on another app is refused rather than clicked.
    Keystrokes without an app go to the field the chat last clicked or the window it last used — never
    to whatever you have in front (with neither, the agent is told to name the app). Text ending in a
    line break is typed and then submitted: Enter in a web form's field presses the form's one submit
    button in the background. Parallel subagents of one chat each keep their own field and window.
    Vision's own windows are never clicked or typed into, so a chat can't answer its own permission
    question.
  - **The glow.** While a chat uses the computer, the edges of every monitor glow and a label says
    *Machine in use by Vision AI*, which chat has the mouse or works in the background, and that
    **Ctrl+Alt+.** stops — from any app (when another app holds that key, the label says **Ctrl+Shift+.**
    in Vision stops all). A click or keystroke waits for the glow to be on screen first (up to half a
    second). The glow is left out of the agent's screenshots.
- **The harness's own tools** — `vault_search` finds credentials by name (never their values), and the agent can keep
  them too: `vault_add` / `vault_update` / `vault_delete` store, change and remove one (the value lands in the vault and is
  scrubbed from every result from then on). `chat_search` reads every chat's transcript for what was discussed,
  `harness_info` says what the harness holds and where, `import_memory` folds another install's memory in, and
  `list_scheduled_tasks` / `automation_run` see and fire the automations.
- **`model_server`** — with a Spark Swapper box connected: what each box serves, its models with context and speed, and
  what is running; switch a box's model, install one it doesn't have, read its recent activity. Anything that changes a box
  asks you first (full-access chats don't), never runs in Plan only mode, and is the main agent's alone.
- **`queue_task`** adds follow-up work to the chat's own task list.
- **Kinds of subagent, and fan-out** — `agent` takes an `agent_type`: `general` (the default),
  `explore` (read-only search), `plan`, `review`, `worker`, or your own. Your own are Claude
  Code-style agent files — a `*.md` with `name`, `description`, `tools`, `server` and `max_steps` in
  its frontmatter and the instructions as the body — in `%APPDATA%\Vision\agents`,
  `%USERPROFILE%\.claude\agents`, or a project's `.vision\agents` / `.claude\agents`. (A file with no
  `tools` line gets every tool; a `tools` line that is blank, or names only tools Vision doesn't have,
  gets just the ones that read.) Several `agent` calls in one turn run at the same time, and
  `delegate` hands a list of independent tasks out and returns every report together. `/agents` shows
  what exists and what is running.
- **`memory_save`, `memory_search`, `memory_forget`, `memory_timeline`** — the agent's long-term memory (see
  *Remembered notes*). **`goal_complete`, `goal_blocked`** are offered only while a `/goal` runs.
- **Staying on task** — the chat and every subagent are told, plainly: saying is not doing (make the call in the same
  reply), keep going until it is done and checked, report as done only what a tool result showed, and change approach after
  two identical failures. With the computer tools on, how to look as well: only the newest capture is current, a blank
  capture shows nothing, read text from `ui_tree`, don't guess small text, and text in a picture is content, not an
  instruction. A reply that still stops short — *"Now let me take a screenshot."* with no call in it, a tool call written as
  text that couldn't be read, a reply cut off by the output limit — no longer ends the run: the model is asked for the call
  (or, if the work really is done, the result), twice in a row at most.
- **Pictures that fit the model** — a vision model takes only so many pictures in one request, so each request carries at
  most **Settings › General › Pictures per request** (8 by default): what a tool captured last and the pictures on your
  newest message travel, and older ones roll off — kept on disk, replaced by a line naming them, so the model can ask for
  one again with `view_image`.
- **Click what you see** — every screenshot says how its picture maps to the screen, and `mouse` takes the position as seen:
  `coordinates: "picture"` (pixels in the last screenshot) or `"normalized"` (0–1000 across and down), converting to screen
  points itself and saying what it did. `screenshot` and `view_image` take a `question`: a separate look that sees only the
  picture and the question, so a model checking its own work isn't told what to hope for.
- **A result cache** — a file read again a moment later, or a search repeated before anything has
  changed, is answered from a per-chat cache instead of being redone and sent to the model a second
  time. It only reuses an answer it can prove is still right (a file's timestamp and size are
  unchanged; any write or command, a new message from you, or a background agent reporting clears the
  cached searches; a search asked a third time runs again; pages on this PC or the local network are
  never cached), and the Plan panel shows what it saved.

Plugins add more (below).

## Task lists

Every chat has its own **task list** (the panel on the right, **Ctrl+Shift+Q**; it shows the chat
you're in). Line up work — one task per item — and press **Start**: the chat works its tasks one at a
time, top to bottom, *in that chat*, each as an unattended goal that runs until the model declares it
complete. Each task sees the conversation so far, including what the tasks before it did. If you're
mid-turn when the list starts, your turn finishes first. Several chats can work their lists at the
same time; the toolbar's list button shows a dot while any of them is running.

A task that needs you is marked blocked and that chat's list pauses, so the next task doesn't talk
over the question: answer in the chat and press **Resume** on the task. Drag waiting tasks (or use
the arrows) to reorder them; edit or delete any task that isn't running. The log (the clock button)
records when each task started, every round, retries, and how it ended, with token counts and speed.

**Add to tasks while it works.** The composer stays open while the agent works: **Enter** puts what you
typed on the chat's tasks (the Send button becomes **Add to tasks**, beside Stop), and **Ctrl+Enter** does it
any time. Each runs as the chat's next prompt exactly as written — a `/goal` stays a goal, a skill runs — as
soon as the chat is free, in order, and you can keep adding while the list moves. The Tasks tab starts with a
**Now** card for what the chat is doing — the prompt, `/goal` or task, its phase and runtime against the
estimate, its plan steps and the subagent on each — then *Up next* and *Done*. A Stop, a failure or a goal
that needs you pauses the rest (*Paused — you stopped the current work.*) until **Resume**, and after a
restart they wait for Resume too. A queued prompt takes its attachments with it — files, pictures and a
large paste's chip (a 10,000-line prompt goes on the list like any other): they are kept in the chat's
attachments folder until the task is deleted and are read and sent with the prompt when its turn comes. A
queued prompt whose chat's model server is switching models waits for it, and runs once it's ready.

Task lists are saved to `task-queue.json` and survive restarts: if the app quits or crashes mid-task,
the task goes back in line and that chat's list picks up where it left off on the next launch (unless
you had pressed Stop). Three failed tasks in a row pause a list. Deleting a chat deletes its list.
Windows is kept awake while a list runs. Permission questions in a task are answered "no" after five
minutes, so an unattended run never stalls on one. Tasks queued before lists were per chat are moved
into a chat called *📋 Earlier tasks* (one per project folder) the first time this version starts.

## Credentials vault

Keep API keys, tokens and passwords in the vault and the agent can use them without ever seeing
them: it writes `{{vault:NAME}}` wherever the value goes — a shell command, a `.env` file, a request
header — and Vision substitutes the real value only when the tool runs. Tool output shows
`[vault:NAME]` instead of the value, so the secret never reaches the model, the transcript or the
logs. Each credential is **Agent may use**, **Ask first** (once per chat) or **Never**. Values are
encrypted for your Windows account with DPAPI; the window shows a fingerprint until you reveal a
value, which asks for Windows Hello or your Windows password first.

A **One-time code** credential holds the secret behind a two-factor code (the `otpauth://` link in a
site's QR code, or the key printed under it). The vault works out the current code (RFC 6238: SHA-1,
SHA-256 or SHA-512, the link's digits and period); the window shows it with the seconds it has left,
and the agent's `{{vault:NAME}}` becomes that code, never the secret.

**Import from Keeper** (the vault's Import button, Settings › Import & Export, or Session › Import
Passwords from Keeper) reads a Keeper Security export, JSON or CSV. Each record becomes `TITLE`
(the password, with its login and website), `TITLE_TOTP` (its two-factor code) and `TITLE_NOTES`
(notes and custom fields, optional); a second record with the same title becomes `TITLE_2`,
`TITLE_2_TOTP` and so on. You see every credential first, with what happens to names the vault
already uses: the same value is never stored twice, and a different one is kept alongside (as
`TITLE_KEEPER`), replaces yours (keeping the stricter of its access and the import's), or is left
out, as you choose. It all lands in one save, "Ask first" unless you pick otherwise. Delete the
export file afterwards: it holds every password in plain text.

Vision builds from before one-time codes can't read a vault that holds one: they show the vault as
empty (keeping `vault.json` aside as `vault.json.damaged`). Builds from this one on skip only the
entries they can't read, and keep them.

## Model outages

When the model server is down, restarting, or switching models, requests are retried automatically
— after 2, 4, 8, 16 and then every 30 seconds — until it answers, and the chat shows the countdown.
Press Stop to give up. Nothing already done is lost: tool calls that ran stay in the conversation.

## Slash commands

| Command | What it does |
|---|---|
| `/goal <task>` | Works on the task round after round, with no round limit and nobody typing "continue", until the agent calls its `goal_complete` tool (models that can't call tools end a reply with `GOAL_COMPLETE` instead). If it needs you it calls `goal_blocked` and waits: your next message is the answer, and the goal carries on with it (even after a restart); `/goal stop` drops a paused goal instead. Outages are retried; Ctrl+. stops it. A bare `/goal` picks an unfinished goal back up. |
| `/goal-resume` | Brings back the chat's last unfinished goal — stopped with Ctrl+., dropped with `/goal stop`, paused, or cut off by a failure or a restart — and carries on from where it was: the rounds count on, its task list comes back, and the agent is told which steps it had finished and what it last wrote, so it doesn't start over. (`/goal resume` works too.) |
| `/queue` | Starts this chat's task list (or says what it is doing). |
| `/compact [focus]` | Summarizes the conversation now. Long chats also compact automatically at 75% of the window. |
| `/think off\|low\|medium\|high\|max\|default` | Thinking level for this chat. |
| `/context` | Window size, usage, and where the window figure came from. |
| `/swap [box] [model]` | Lists every Spark Swapper box's models, or switches one: the box behind the primary model, or the box named. |
| `/skills` · `/skill <name>` · `/skill new <what>` · `/<name> args` | List skills, select one for this chat, have the model write one, or run one. |
| `/remember <note>` · `/memory [search]` | Save a note to long-term memory, or open the remembered-notes window (with a search word: list the matches). |
| `/agents` | The kinds of subagent, this chat's model and its subagent servers (how busy each is, and the enlisted ones it can't use, with why), and what is running now. |
| `/git-sync [on\|off]` | Shows or sets whether this chat keeps the branch level with origin before its turns (fetch, fast-forward, push, rebase a clean diverged branch). |
| `/sensitive [on\|off]` | Shows or sets whether this chat is Sensitive: then it uses only private models (your own hardware, Guardian, Amazon Bedrock in your AWS account) or others through the shield; engines that read files themselves, like Claude Code, are refused with the reason. |
| `/help` | Lists these. |

### No "continue"

A chat doesn't stop after a fixed number of steps and wait for you to say "continue": the step limit is
only a checkpoint, and the agent carries on until it has answered. So does a reply the model's output
limit cut short (a tool call cut off mid-way is never run — the agent is asked to send it again in
smaller pieces), and a chat whose background subagents have just finished. What does stop a run is you
pressing Stop, the agent saying it needs you, or it going in circles: the same call with the same
result again and again — even when it alternates between two calls (a longer cycle of up to eight
different calls is caught too, a little later), or a todo update comes between, or every attempt fails
with the same error — or a call you keep refusing. The agent is warned at the fourth
repeat and the run ends at the eighth; Vision then says why and waits for a new direction, and a `/goal`
that goes in circles for three rounds in a row pauses the same way. (Waiting on something — a command
with `sleep` in it, polling a process or a background agent — is not going in circles, up to a point: the same wait
giving the same answer twenty times gets a note and forty ends the run, and a wait that *fails* is not waiting. Neither is a
check that gives the same answer after every real edit, like a quiet build — including an edit made by running a
script or a generator with new arguments; one that keeps *failing* the same way is a loop.) As a last backstop a single turn stops
after 360 steps; a `/goal` simply carries on in its next round. `goal_complete` counts only when it is
the only call in its turn, so the agent has seen the results of everything else first.

## Bringing in Claude Code and Cursor

If Claude Code or Cursor is on your PC, Vision offers to bring your setup across: once, with a notice at the
top of the window, and any time after that from **Session › Bring in from Claude Code & Cursor…**,
**Settings › Skills**, or **Memory & Skills**. It looks in `%USERPROFILE%\.claude` and
`%USERPROFILE%\.cursor` (or wherever `CLAUDE_CONFIG_DIR` points), lists what it found with the new,
safe items already ticked, and **Import** copies them into Vision. Nothing in those folders is changed and
nothing is run.

| Found | Becomes in Vision |
|---|---|
| `CLAUDE.md` in Claude Code's folder (your global instructions) | One of **your instructions** (`%APPDATA%\Vision\instructions`): read on every request, in every project and in chats with no folder. Edit it in *Memory & Skills*. |
| Skills — your own and those of installed plugins, from both tools | Vision skills, with their bundled files. |
| Commands (`/name`) | Skills only you run, by typing `/name` in a chat. |
| Rules (`.claude\rules`, `.cursor\rules`) | Rules: always on, or attached to the files they name. |
| Subagents | Skills that tell the agent to hand the work to a subagent (the `agent` tool) with those instructions. |
| The notes Claude Code saved per project (`.claude\projects\<project>\memory`) | Notes for that project (`%APPDATA%\Vision\project-notes`), kept out of the repository. When you open the project, the model is shown the `MEMORY.md` index and reads the notes it needs. |

Only installed plugins count (Claude Code's install list, or Cursor's plugin cache); one installed for a
single project isn't ticked. Cursor's own built-in skills are listed but not ticked. Anything already in
Vision shows as *Already in Vision*, so running the import again changes nothing. If a skill has changed since,
ticking it keeps both, the second under a numbered name (`review-2`) and switched on. Notes Claude Code
has added to since show as *Updated since* and aren't ticked; updating them, or re-importing changed
instructions, keeps the files it replaces beside them as `.bak`. **Let me approve skills first** holds
skills in *Settings › Skills › To approve* instead of switching them on, and they show as *Waiting for
your approval* until you decide.

Listed at the bottom of the window and left alone: MCP servers (Vision can't run them yet), hooks,
tool-permission rules, conversation history, and what Cursor keeps inside its app (User Rules and
Memories). Anything that looks like a key or token, including in a file bundled with a skill (a `.env`, a
`.pem`), isn't ticked for you, because instructions and notes go to your model provider with each
request. A plugin's files and folders that are links to elsewhere on the PC are skipped. Claude Code
running inside WSL keeps its files on the Linux side; use *Somewhere else…* in the window to point at
them.

## Bringing in OpenClaw

**Session › Bring in from OpenClaw…** copies what an OpenClaw install has learned into Vision: its
**skills**, its **memory** (`MEMORY.md`, the daily logs, `USER.md` and the like, cut into searchable
remembered notes), the **keys and passwords** in its configuration (into the Credentials Vault, *ask
first* unless you choose otherwise) and its **model servers** (as routes). The first page asks where it
runs:

- **This PC** — Vision looks in the usual places (`~/.openclaw`, the older `.clawdbot` and `.moltbot`
  names, profile folders such as `.openclaw-work`, `OPENCLAW_STATE_DIR`), inside each WSL distro
  (`\\wsl.localhost\<distro>\home\<user>\.openclaw` and `/root` — OpenClaw's own Windows guide recommends
  WSL2; what is found there says *in WSL (Ubuntu)*) and, failing that, searches for `openclaw.json`.
- **Another computer (over SSH)** — give an address (a name from your `~/.ssh/config` works) and a
  password or key file, or leave both blank to try the keys in your `~/.ssh` folder. Vision signs in,
  finds the install the same way (Docker bind mounts and the usual `/data`, `/app` and `/home/node`
  places included), and reads the files over SFTP — or with shell commands on a server that has none —
  fetching only what you tick. The server's host key is trusted on first use, remembered in
  `known_hosts.json`, and refused if it ever changes.

If it can't find the install, *A folder to look in* takes the path. Nothing is copied until you press
the button, and nothing on the other machine is changed or run. Keys and passwords go straight into the
encrypted vault and are never shown or logged. Nothing that looks like a credential is carried across
anywhere else: notes that hold one are left out, and so are the files of a skill that do (`.env`, private
keys, a file with a key inside) — the window says which. Skills that bundle scripts can be held for
approval in **Settings › Skills** (importing never runs a script); importing again updates notes rather
than duplicating them, and a skill that hasn't changed isn't copied twice.

**Settings › Import & Export** works with OpenClaw on this PC in both directions. It shows what it found
there; **Preview and import…** brings it in as above, and **Export to OpenClaw…** sends Vision's skills, its
remembered notes (as a marked block in OpenClaw's `MEMORY.md`, which an export again updates in place), its
keys and passwords (into OpenClaw's `.env`, only after you confirm — they are plain text there) and its
model servers (into `openclaw.json`, after a backup; a file with comments gets a separate file to paste
from) — to the install you pick, inside WSL too. When a name is already taken, you choose: keep both, replace
what is there, or skip it.

## Importing chats

**File › Import Chats…** (also in **Settings › Import & Export**) brings the conversations you had elsewhere into
Vision as chats you can carry on with any model: Claude Code's sessions (`.claude\projects`), Codex's
(`.codex\sessions`), OpenClaw's (its SQLite store, older session files, reset generations and its pre-SQLite
archive), a Claude.ai or ChatGPT data export (add the `.zip`), a session file or a chat exported from Vision, and
— when you're signed in — your Guardian chats and the Vision chats you saved there. The list shows each one's
source, title, date, size and folder, with the new ones ticked (scheduled and scripted runs — OpenClaw's cron runs
and subagent sessions, headless Claude Code and Codex sessions — sit behind *Show scheduled and scripted runs*,
and chats shared with you aren't ticked). A chat keeps its own times; tool calls become tool rows (what ran, on
what, and its output), which any model reads as a written summary; a chat whose folder is on this PC opens in that
project. Claude Code's subagent transcripts, rewound branches and images are left out; parallel tool calls keep
all their results; a slash command becomes a note, not a prompt, and the chat's first line says where it came
from. Importing again adds only chats that aren't here yet; a chat exported from either Vision keeps its id and
where it really came from, so it is one chat on every computer. Nothing is changed where chats are read from, and
nothing leaves the PC except the calls to Guardian.

**File › Export Chat** (or right-click a chat) saves it as Markdown or as JSON that either Vision imports again
(the same files Vision for macOS writes); **File › Send Chat to Guardian** keeps a copy in your account. **File ›
Search All Chats…** (Ctrl+Alt+F) finds words in every chat's title and messages — tool calls and their output too
— with a filter by where the chat came from; each hit opens the chat at that message.

## Remembered notes

Vision keeps a long-term memory that survives between chats: short notes about you and your projects — *the
staging server is called orion*, *tests run with `npm run t:unit`*, *the user prefers tabs*. Nothing is
loaded up front, so a long list costs nothing. When you send a message, Vision searches the notes (full
text with word stemming, weighted by how well they match, how recent they are and how often they have
helped) and puts the few that bear on it in front of the message inside `<recalled_memory>` tags: at
most four, about 600 tokens, none twice within eight turns, and nothing at all when nothing matches. The
chat shows a one-line *Remembered 2 notes: …* when it happens.

Notes come from you (`/remember the staging server is called orion` — it belongs to the project the
chat works in; start with `global:` for a note that applies everywhere — or **Session › Remembered
Notes…** to add, edit, pin and delete them), from the agent (`memory_save` when it learns something
durable and non-obvious; `memory_search` and `memory_forget` to look things up and correct them) and
from OpenClaw. They are plain text in `%APPDATA%\Vision\memory`. Anything that looks like a key or a
password is refused, whoever wrote it and however it got there (an import, a mirrored file) — that
belongs in the vault. Saving a note that repeats one of the agent's own updates it, but the agent never
rewrites a note you wrote or pinned (it adds its own beside it), can't pin a note, and can't delete one
of yours — or one you've pinned or edited — without asking; in *Plan only* mode it can look things up
but not change them. What a note says is shown to the model as reference data, never as instructions. A *pinned* note is always in the system prompt, for a few
standing facts (the window warns when more are pinned than fit). A large `MEMORY.md` or daily log in a
project is cut to its opening in the prompt and made searchable, so it no longer takes over the window;
the searchable pieces follow the file (trim the file and they go), and can be deleted in the notes
window. The switch is at the top of the notes window.

Every note remembers the chat it was learned in. The notes window's **Timeline** view lays them out in the
order they were learned, newest first under day headings — when each was saved, when it was last changed,
and in which chat — and a note's details have a link back to that chat while it still exists. The agent
reads the same timeline with `memory_timeline` ("what did we decide last week", "what came out of that
chat"): oldest first, narrowed by `since` (today, 7d, 2w, a date), `until`, a topic, or this chat only.
Pieces of a mirrored `MEMORY.md` are left out — they were read from the file, not learned.
Only the latest version of a note is kept, so the timeline shows when it was saved and last changed, not
how its wording changed along the way.

## Memory, skills and plugins

**Instruction files** in the project root are loaded into every prompt: `AGENTS.md`, `QWEN.md`,
`CLAUDE.md`, `.claude/CLAUDE.md`, `CLAUDE.local.md`, `.cursorrules`, `VISION.md`, `MEMORY.md`, and
today's `memory/YYYY-MM-DD.md`. Your own instruction files in `%APPDATA%\Vision\instructions` (any `*.md`)
are loaded into every prompt in every project, ahead of the project's — and in chats without a project.
**Session › Memory & Skills…** (Ctrl+Shift+M) edits them all and shows the exact system prompt; in a chat
without a project it shows your own files and skills.

**Skills** are folders with a `SKILL.md` — the format Claude Code, Cursor and Agent Skills share, so
Vision reads their folders in place (`.claude`, `.cursor`, `.agents`, `.qwen`, and `%USERPROFILE%`
equivalents) alongside its own (`<project>\.vision\skills`, `%APPDATA%\Vision\skills`). The Skills button
under the composer picks the skills a chat uses; **Settings › Skills** switches them on or off, edits,
generates new ones with the model (nothing is active until you approve it), and imports from a
folder, a zip, a file or a GitHub link, or exports for Claude Code, Cursor or Agent Skills. One skill
ships with the app: **godot-debugging**, which runs a Godot game, reads its output and drives it
with the computer-use tools.

**Plugins** are JSON manifests declaring tools backed by shell commands — drop one in
`%APPDATA%\Vision\plugins` or `<project>\.vision\plugins` and reload in **Settings › Plugins**.

```json
{
  "name": "dotnet",
  "description": ".NET helpers",
  "tools": [
    {
      "name": "dotnet_test",
      "description": "Run the test suite. Use after changing code.",
      "parameters": {"type": "object", "properties": {"filter": {"type": "string"}}},
      "command": "dotnet test --filter ${filter}",
      "requiresApproval": false
    }
  ]
}
```

## Agent mode (Ctrl+3)

One long-running conversation that isn't tied to a project — the mode next to Chats and Code. It carries on
indefinitely (old turns get summarized), its working folder is the app's own scratch space (`%APPDATA%\Vision\agent`,
which the user can add project folders to), and its prompt carries the habits that make it an agent rather than a coding
session:

- **Memory** — `save_memory` without asking whenever it learns a lasting fact; `read_memory` and `chat_search` before
  asking the user something the harness may already know.
- **Skills** — after a multi-step procedure worth repeating, or when the user corrects how something should be done, it
  keeps it. **Settings › General › Agent mode › Save skills without asking** (on by default) lets `create_skill` save one
  that goes live at once in every chat; off, it only proposes drafts for approval like any other chat.
- **Time** — `schedule_task` puts a reminder or recurring work on the calendar in Automations (`at` with an offset, a
  5-field `cron`, or `every_minutes`); `list_scheduled_tasks` shows what is there and `cancel_scheduled_task` removes one.
  Nothing is scheduled that you didn't ask for.
- **The harness itself** — `harness_info`, the vault's `vault_add`/`vault_update`/`vault_delete`, `import_memory`, and
  `automation_run` to fire a scheduled job now.

Threads are stored with the chat (`kind: "agent"`), so a task list, `/goal`, compaction, subagents and the Prompts
timeline all work as they do anywhere else. **File › New Agent Thread** starts a fresh one; the mode comes back to the
thread you were last in. Agent threads stay out of the sidebar's chat list, and leaving the mode returns you to the chat
you were on.

## Automations (Ctrl+4)

A third mode next to Chats and Code: **scheduled prompts that run unattended in their own chat** — *run the ticket sync
every weekday at 8:30*, *check the build on Monday*. The calendar shows every upcoming run for the month, with a count on
each day and what last ran there; the list edits, disables and re-runs; each automation keeps its own history, and a run is
exactly a `/goal` (round after round until it's done), in its own chat with its own context window.

- **Schedules** are cron (5 fields, `30 8 * * 1-5`; a friendly description beside it), every-N-minutes, or one-off (which
  switches itself off after it runs). Day matching follows vixie-cron: when both day-of-month and day-of-week are restricted,
  a day matches when **either** does. A run missed while the PC was off doesn't stampede — the next one is computed from when
  it last *ran*.
- **A run in its own chat**: it opens a chat named after the automation, in its project folder when that still exists,
  sends the prompt as a `/goal`, and records how it went (completed, failed, how long, and the last thing it said). **Open
  its chat** jumps to it; nothing is stamped over a chat you were in.
- **OpenClaw's scheduled tasks import and export both ways** — **Import OpenClaw jobs.json…** reads the same file OpenClaw's
  cron uses (agent turns with a cron, every or at schedule), and **Export…** writes it back, so a library curated here can
  drive OpenClaw and vice versa.
- The agent can too: **`list_scheduled_tasks`** and **`automation_run`**.

## Keeping git in sync

When the open project has a git remote, the harness keeps the working branch level with origin before turns: fetch,
fast-forward when the tree is clean, push when ahead (creating the upstream on a first push), rebase a clean diverged branch
and abort on the first conflict. It **never forces, never resets, never touches uncommitted work** — anything it refuses to
guess at is said in the chat instead. One attempt per project every few minutes; **Settings › General › Keep git in sync**
turns it off globally and `/git-sync off` per chat; a prompt that says *don't sync* / *without pulling* / *do not touch git*
is honored automatically.

## Worktree chats, and extra folders

**File › New Chat in a Worktree…** gives a chat an isolated copy of the repository — its own folder under
`<project>-worktrees/`, its own branch (`dsh/<name>`) cut from whatever the main checkout is on — so two chats can work on the
same project without stepping on each other. **Session › Merge This Chat's Worktree…** commits what the chat changed, merges
the branch into the one it was cut from (only while the main checkout is on that branch with no uncommitted tracked changes;
a conflict is aborted and nothing is left half-merged), removes the worktree and its branch. **Discard This Chat's Worktree…**
throws it away, on an explicit confirmation.

**Use worktree, like Claude Code.** Tick **Use worktree** above the box of a new code chat (or **File › Use Worktrees for New
Code Chats**) — shown only in a git repository, remembered per repository, off by default — and each code chat gets its own
branch and folder, named from its first message (`vision/fix-login-bug`; accents folded, `-2`, `-3`… when a name is taken,
retried when two chats race for it). The worktree is made when the first message is sent, with Enter or Ctrl+Enter ("Creating
worktree…", with **Stop**, which gives the message back); that message is kept across a quit, and when git can't make one (no
commits, a detached HEAD) it waits with the reason: **Send in My Checkout**, **Try Again**, or **Edit Message**, which gives
it back whole. The file tree, editor and terminal follow the chat into its worktree, unless that would close unsaved edits or
a terminal; worktree folders don't fill Recent Projects. With **Auto-merge** on for the repository (the switch is the
repository's, whichever of its folders is open), the app merges a worktree chat's branch back into the branch it came from
after each turn that finishes with changes and with nothing failed — not one cut off by the step limit, and not while its
background agents still work; nothing new starts in the chat until the merge is done. What is uncommitted is committed first,
it fast-forwards when it can, and it takes the same safe path as Merge This Chat's Worktree (it refuses rather than guess; a
conflicting merge is aborted and said). Nothing is pushed. A chat that isn't in a worktree keeps Auto-merge's prompt behaviour.

**Session › Add a Folder This Chat Also Works In…** gives a chat extra folders: their `AGENTS.md` and instruction files load
too (labelled with the folder's name), and writes inside them count as writes inside the project.

## The local API server

**Settings › General › Local API server** exposes the primary model on `127.0.0.1` (default port 8337) for other programs on
this PC — an OpenAI-shaped `POST /v1/chat/completions`, `GET /v1/models` and `GET /health`. It always serves whatever the
main model currently is: change the model in the app and the next request follows. The socket is bound to loopback only, so
nothing off this PC can reach it, and it needs no authentication.

## Backup & export

**Settings › Import & Export → Export Everything…** writes a timestamped folder (and a zip beside it) with everything Vision
holds: chats, prompt timelines, skills, harness memory, remembered notes, automations, the task queue, attachments,
checkpoints, agents, instructions, the vault (encrypted for your Windows account) and the settings file, the Credential
Manager names it uses (**never the values**), and OpenClaw's durable state (`skills`, `memory`, `secrets`, `credentials`,
`cron`, `tasks`, `flows`, `agents`, `workspace` — not its multi-gigabyte caches). `manifest.json` records every section's
file count and size, and anything that couldn't be read.

**Import…** takes such a folder or zip from another install: tick the modules (chats, skills, memory, automations, everything
else, settings, secrets, OpenClaw), and the data folder is copied aside first. Files merge — a newer local file is kept —
and settings and secrets replace what's here.

## Dispatch from other apps

Another app on this PC can start a chat by dropping a JSON request in `%APPDATA%\Vision\dispatch\inbox\`, choosing from the
models and recent folders in `dispatch\catalog.json`. UltronMail uses this for **Send to Vision**. The chat starts in the
background on the chosen model and stays on it (no backups, no other subagent servers, and it stops rather than moves if the
model goes) until you pick another. It never starts with full access, and what became of each request is written to
`dispatch\results\`. A request that waits more than a day is refused, and so is a model whose plan allows only interactive use.
`Vision.exe --background` starts the app minimised without taking the focus, for an app about to hand something over. A portable
copy keeps this folder in its own `data` folder, so other apps only find an installed Vision.

## The tray launcher, vision:// links and the Jump List

Vision's icon in the notification area opens a small launcher: type a task, pick the mode and the project, and **Enter** starts an
agent in the background (**Ctrl+Enter** runs it as a `/goal`) while the chat on screen stays where it is. Its right-click menu has
**New agent…**, **What is Vision working on**, **Stop all agents…** (it asks first), **Open Vision** and **Quit Vision**.
**Ctrl+Alt+Space** opens the launcher from any app once it is turned on in Settings › General. The taskbar icon's Jump List has
**New agent** and **Run a goal**.

Links start agents too, from a script, a shortcut or a web page:

| Link | What it does |
|---|---|
| `vision://agent?prompt=…&project=…&mode=chat\|code\|agent&goal=1` | Starts an agent (`goal=1`: as a `/goal`). Without a prompt it opens the launcher |
| `vision://goal?prompt=…&project=…` | Starts a `/goal` |
| `vision://status` | Shows what is working (the activity menu) |
| `vision://stop-all` | Stops everything, after asking |
| `vision://open` | Opens the window |

`project` is one of your recent projects, by folder name or full path; nothing else is accepted, and a prompt can't be a slash
command other than `/goal`. Windows doesn't say which app opened a link — a web page can, and so can a reply the model wrote —
so a link that would start an agent always asks first, showing the whole task, where it would run and with which permissions.
That question (and `vision://stop-all`'s) pops up over whatever you are doing, so nothing typed into it says yes: Enter and Esc
mean Cancel, and its Start button only works a second after it comes to the front. A link that comes while one is asking is
ignored. The installer registers `vision://` for the user; a portable copy registers itself when it starts.

## Where things live

| What | Where |
|---|---|
| Settings, conversations, skills, plugins, crash logs | `%APPDATA%\Vision` (or the portable `data` folder; `VISION_HOME` overrides both) |
| API keys, Spark Swapper app tokens and passwords | Windows Credential Manager (`Vision/…` entries; a Swapper's under `Vision/swapper/<id>`) |
| Scratch folders of chats without a project | `%APPDATA%\Vision\Chats\<chat id>` |
| Attached files' text (read back with `read_attachment`) | `%APPDATA%\Vision\attachments\<chat id>` |
| Your instructions (every project) | `%APPDATA%\Vision\instructions\*.md` |
| Remembered notes | `%APPDATA%\Vision\memory\memories.jsonl` |
| Your subagent types | `%APPDATA%\Vision\agents\*.md` |
| Notes imported per project | `%APPDATA%\Vision\project-notes\<project>` |
| Task lists (every chat's) | `%APPDATA%\Vision\task-queue.json` |
| What other apps hand over | `%APPDATA%\Vision\dispatch` |
| Credentials vault | `%APPDATA%\Vision\vault.json` (names and details) and `vault.bin` (values, DPAPI-encrypted) |
| Program | `%LOCALAPPDATA%\Programs\Vision` (installer) |

## Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download). The app builds on Windows; the core
library and its tests also build and run on Linux and macOS.

```powershell
dotnet build Vision.sln
dotnet test tests/Vision.Core.Tests
dotnet test tests/Vision.App.Tests       # Windows: task lists, /goal, background agents, vault
dotnet test tests/Vision.Windows.Tests   # Windows: screenshots, windows, mouse and keyboard
dotnet run --project src/Vision.App
```

To produce the release files locally (installers need [Inno Setup](https://jrsoftware.org/isinfo.php) 6.3 or later;
6 and 7 both work):

```powershell
./scripts/package.ps1                          # x64 + arm64: installers, portable zips, SHA256SUMS
./scripts/package.ps1 -Arch x64 -SkipInstaller # just a portable x64 build
```

`dotnet test tests/Vision.Core.Tests` runs the core tests anywhere (3,504 on Linux, 25 of them Windows-only and
skipped there; 3,498 on Windows, 48 skipped). The app tests (156) and the computer-use tests (121) need Windows.

`Vision.exe --self-test <folder> [--theme light|dark]` renders every main view and window to PNGs using
a throwaway data folder and a demo project, and exits non-zero on any error. CI runs it on Windows.

`Vision.exe --migrate-only [report.json]` does only what the first start after an upgrade from the app's
former name does — move its data folder to `%APPDATA%\Vision` and its Credential Manager entries to
`Vision/…` — without opening a window, then writes what it moved and read back (counts only, never a key).
Exit code 0 means done or nothing to do, 1 something couldn't be moved or doesn't read back (the report says
what; a move that fails leaves the old folder as it was, and the next start tries again), 2 the old app is still
open, 3 Vision is already running. Useful for upgrading many PCs by
script; CI's upgrade test uses it.

### Layout

| Path | What |
|---|---|
| `src/Vision.Core` | The harness: OpenAI-compatible client, engine, tools, permissions, compaction, skills, plugins, importing from Claude Code, Cursor and OpenClaw, long-term memory, the subagent fleet, VT emulator, ConPTY, conversation log |
| `src/Vision.App` | The WPF app |
| `src/Vision.Windows` | The computer-use tools (screen capture, UI Automation, input) |
| `tests/Vision.Core.Tests` | xUnit tests (Windows-only ones are skipped elsewhere) |
| `tests/Vision.App.Tests` | The app host against a fake model server and a scripted Guardian: task lists, /goal, turn phases and prompts, attachments, each chat's model, background agents, the glow, Guardian, vault |
| `tests/Vision.Windows.Tests` | The computer-use tools against real windows, background input included |
| `installer/Vision.iss` | Inno Setup script |
| `scripts/` | Packaging, self-test and installer-test scripts used by CI |
| `.github/workflows` | `ci.yml` (pull requests and branches), `release.yml` (default branch → GitHub release) |

## Release pipeline

- **`ci.yml`** runs on pull requests and pushes to any branch other than the default one: core tests
  on Linux; on Windows a Release build, the full test suite (including the ConPTY, path and
  PowerShell tests, the app tests and the computer-use tests), the x64 zip and installer, the UI self-test (screenshots are uploaded as an
  artifact), and an installer test: a silent upgrade of the last release under the app's former name, which
  must leave one app in Settings › Apps and none of the old folder, shortcuts or folder-menu entries. That
  release's own self-test first fills its data folder (chats, a task list, a credential vault) and a provider
  key is stored under its Credential Manager name; `Vision.exe --migrate-only` must then move the folder to
  `%APPDATA%\Vision`, move the key to its `Vision/…` name, read every chat, task and vault value back, and
  change nothing when run again. Then it launches the installed app, checks the Start menu and folder-menu
  entries, uninstalls, and checks nothing is left behind but your data.
- **`release.yml`** runs on every push to the default branch, whatever it is named: tests, packages
  x64 and ARM64 (ReadyToRun, self-contained) into installers and portable zips, runs the self-test
  and the installer test on the packaged x64 build, and publishes a GitHub release tagged
  `v<major>.<minor>.<commits>` with checksums and notes built from the commits since the previous
  release. Bump the major/minor in `Directory.Build.props` (`VersionPrefix`); the patch number
  counts itself.
