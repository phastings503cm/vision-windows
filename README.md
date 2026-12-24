<p align="center">
  <img src="assets/logo-256.png" alt="Vision for Windows" width="112" />
</p>

<h1 align="center">Vision for Windows</h1>

<p align="center">
  A native Windows coding agent that <em>is</em> the harness. It runs the tool loop itself and talks
  straight to an OpenAI-compatible model server — a DGX Spark or Strix Halo on your LAN, a local
  Ollama or LM Studio, a GLM, Kimi, DeepSeek, Qwen, OpenAI, Fireworks AI or DigitalOcean plan, Claude on
  the Anthropic API, Amazon Bedrock, or your organization's Guardian. No Node, no sidecar process, no web view.
</p>

<p align="center">
  <img src="assets/screenshots/turn-and-tasks-dark.png" width="920"
       alt="Vision working through a goal: the turn card in Execution with its runtime against the estimate, the task list's Now card with each step's subagent and model, and two prompts queued behind it" />
</p>

---

This is the Windows edition of [Vision for macOS](https://github.com/phastings503cm/vision-mac), written in C#
(.NET 10, WPF). The agent engine, tools, permission model, skills, plugins and conversation format
match the macOS app (this release matches Vision for macOS 0.26); the shell, terminal, paths,
secrets and installer are Windows-native.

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
| Z.ai GLM, Kimi, Qwen, DeepSeek, OpenAI, Anthropic, Fireworks AI, DigitalOcean plans | hosted | **A subscription or API plan** (DeepSeek and the Anthropic API also have their own cards) — see *Subscription plans* |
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
its context, the Swapper version — with **Open its web page** and a **⋯** menu with **Rename…** and **Remove…**, and each box's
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
- **Subagent** — subagents may run on it: on the primary, next to the chat; on any other model, chats on other
  models may hand it side tasks (see *Subagent servers*, below). Any route can be one — the primary, Amazon
  Bedrock, a plan, Guardian's models, Claude Code.
- **Backup** — *use if the primary fails*. When the primary doesn't answer a turn before saying anything
  (no connection, a timeout, 401/403, 404, 408, 429 or a server error), the same request goes to each
  backup in turn, and the chat says *Spark didn't answer (HTTP 503), so this turn ran on Kimi Code.*
  A turn is never switched halfway through; if every backup fails too, the usual outage retries take
  over. Subagents don't use backups — the fleet moves their tasks itself. For the next minute the primary is
  tried last — ten minutes after a timeout (a server that takes the request and says nothing costs the whole
  wait each time), or as long as a rate limit asked — and every chat on that primary shares what one learned.
- **Private** (the lock) — the model may see sensitive data; every other model gets it masked (see
  *Sensitive data*). A route is private by default only when its address is on your own network:
  `localhost`, a private, link-local or Tailscale (100.64.0.0/10) address, a single-label host name, or
  a name ending in `.local`, `.lan`, `.home`, `.home.arpa`, `.internal` or `.ts.net`. Everything else —
  Bedrock and every plan included — is not private unless you switch it on.

A route that is off is never used and stays in the list, greyed; the primary can't be switched off
until another route is primary. **Add ▾** offers a Spark Swapper (connection code), a subscription plan, Z.ai
(GLM), Kimi Code (Plus, Pro, Max or Ultra), DeepSeek, the Anthropic API (key), Amazon Bedrock, or any other
OpenAI-compatible server, with **Setup Wizard…** at the bottom; **Test All** checks every route that is on and shows the result as a dot beside it
(its **▾** has **Test Primary Only**). Each row has **Edit…** and a **⋯** menu (also on right-click) with
**Duplicate** and **Remove…**. **Duplicate** copies a model's whole setup — address, headers, model, context
window, thinking, privacy, certificate and API key — into a new row named "<name> copy" just below it,
switched on with no role, and opens it in the editor, so another model on the same account is one field away.
Each route keeps its own Credential Manager entry, so removing one never takes the other's key. Claude Code
rows have only **Remove…** (their **Edit…** opens **Settings › Claude Code**). Saving a route under a new name
or model keeps its place in the list (and the primary stays the primary); if another route already has that
name and model, the saved one gets a number instead of replacing it. A route you add by hand with the name and
model of one you have isn't saved: Vision says so, suggests a free name, and leaves the route you have, its key
and the primary as they were. The setup wizard updates the route when it is the same server's, and gives the new one
a number when it isn't. The model menu under the composer
groups routes the same way (Primary, Subagents, Backups, Other), with a lock or a shield beside each, and —
while you are signed in to Guardian — Guardian's models under **Guardian** (see *Guardian*).

**Each chat has its own model.** Picking a model in the menu under the composer changes that chat only
(it is stored with the conversation): two projects open side by side can run on two different servers
at once. A new chat starts with what its project's chats last chose, else the primary — the primary is
what new chats and projects start with, and leads nothing else. Everything a chat does — its turns,
retries, `/goal`, its task list, compaction, its subagents unless other models take them — uses that
chat's model. The thinking menu offers only the levels the chat's model takes (GLM-5.4 and GLM-5.3:
Low, High, Max; Kimi K3.1 Pro: Low, High, Max; Fireworks: Off, Low, Medium, High — without Off for Kimi
K3.1 Pro; Kimi K2.6: Off, On; Kimi K2.7 Code: none — it always thinks).

When a server refuses a setting it doesn't take ("invalid temperature: only 1 is allowed for this
model"), Vision leaves that setting out, tries once more, remembers it for that server and model
(`request-adaptations.json` in the data folder), and says so in one line in the chat instead of failing.
Only optional settings are ever left out this way (temperature, thinking, max_tokens and the like): a
refusal that points at the messages, the tools or the model is reported as it is, and a lesson of that kind
saved by an earlier build is dropped when the file is read.

### Subagent servers: each chat's model leads its own pool

**Every model has a Subagent switch**, the primary included. Ticked, subagents may run on that model. On the
primary they work next to the chat, under the same address and key, so a single model can already work on
several parts of a job at once. On any other route — a second DGX Spark, Amazon Bedrock, a subscription plan,
the Anthropic API, Claude Code — ticking it means chats on other models may hand it side tasks. Signed in to
Guardian, the same goes for Guardian's models (the **Guardian** group under the routes, or *Use for subagents*
in Settings › Guardian; nothing is saved as a route).

**Nothing changes until you choose.** For a model you never set this for, a chat's own model runs that chat's
subagents, and the other models take none, so settings saved by an earlier version behave exactly as before.
Your choice is stored either way (in `settings.json`: `subagentWorker` for a yes, `subagentsOff` for a no). A
model you untick stays off subagents whoever leads, also for a chat that runs on it. A model nobody decided
about shows unticked unless it is the primary, yet a chat running on it still runs its own subagents there; its
tooltip says so, and the model menu of such a chat shows it ticked. Untick it there, or tick and untick it in
Settings, to say no. Under a primary nobody decided about, **Take theirs too** also lets chats on other models
hand it side tasks.

**How many, and on which model.** Under a model that allows subagents, a line of its own has **N at a time** —
4 on the primary and 2 on the others unless you say otherwise, up to 16, and never more than the route's
**Requests at a time** allows (choose 1 for a server that works on one request at a time, such as Ollama or
llama.cpp with a single slot: more would only wait in line) — and **on …**, the model subagents use there:
**Same model** (**Same model as the chat** on the primary), another model the server is known to serve, or
**Another Model…** to type one in the editor. A cheaper or faster model of a hosted service works well here.
Its context window and output limit are what the server says of that model, not the figures set for the
route, and it never gets the route's thinking level; a server of your own that serves a single model keeps
using that one. (Amazon Bedrock's **Change…** and **Sign in again** stay with the row's own buttons, so they
never read as changing the subagents' model.) The line also says why a model may get none, or none of some
work: *Kept free for the chat: the other models take the subagents.* (on the primary, while **When those are
all busy, let subagents use the chat's own model too** is off), *Not for the queue or a goal: this plan is for
interactive use only.*, or *· the same machine as Spark 1: a chat uses only the first of them*. The route
editor (**Edit…**) has a **Subagents** section with the same settings — **Allow subagents**, **At the same
time** and **Subagents' model** (blank: the model above; the list offers what the server is known to serve) —
and says, as you edit, when more at once uses up a plan or a bill faster.

**The card above the list** says where subagents run for chats on the primary: *Subagents run on Spark, next
to the chat, up to 4 at a time*, *Subagents run on Spark with qwen-small, next to the chat, one at a time*, or
*Spark leads · subagents run on 1 other model first, up to 6 at a time*. When they are off it says **Subagents
are off** and has an **Allow on …** button. With other models ticked it shows them as chips ("Bedrock ×2"),
and while the primary allows subagents too it has **When those are all busy, let subagents use the chat's own
model too**. It says what more subagents at once cost on Amazon Bedrock ("billed to your AWS account"), a plan
or a metered service. The model menu under the message box has **Subagents — on Spark, Amazon Bedrock** (or
**Subagents — off**): a tick per model that is switched on, this chat's own model included and marked **(this
chat's model)**, and **Subagent Settings…**; the menu stays open while you tick. A chat on another model leads
its own subagents the same way, and its model menu says where they run.

**Off means off.** When no model allows subagents for a chat, that chat has no `agent`, `delegate`,
`agent_status` or `agent_stop` tool, and its prompt says nothing about them (background programs and the task
list stay). The same goes for unattended work (the task list, `/goal`) when the only models that allow them are
for interactive use only. When only one subagent can work at a time, the chat is told that handing out several
is no faster, and to keep one for a long search or a review. The card, the model menu and `/agents` say how to
turn them on.

**The pool.** A chat's *pool* is every model that allows subagents except the chat's own machine, one route
per machine (a Spark serves one model at a time), without Guardian while signed out, without what a Sensitive
chat may not use, and without plans for interactive use only while the chat works unattended (its task list, a
`/goal`). So a chat on Spark B can hand work to Spark A, and a chat on Spark A to Spark B. With other models
in the pool, side tasks go there first; *When those are all busy, let subagents use the chat's own model too*
decides whether the chat's model takes the overflow.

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

**A subagent that didn't finish says so.** One that stopped answering, or ran into its output limit before it
wrote a report, is reported as failed, not finished — *It stopped answering before it was done* or *It ran into
the output-token limit before it was done* — with the last thing it said. A report cut off by the limit is
marked *[The report was cut off here by the output-token limit.]*, and one that ends on what it would do next
is marked *[It ended here, without doing what it says last.]* The files a subagent changed show in the chat
like the chat's own changes: in **Changed files**, in an open editor, and in the pictures of the work the chat
shows or offers (see *Seeing the work after each iteration*). That includes the subtasks of `delegate`, a
subagent that failed or was stopped half way, and a background agent, whose changes show once it ends (in
**Changed files**, while it works).

**`/agents`** shows where subagents run (or that they are off, and how to turn them on: tick **Subagent** in
**Settings › AI Models** or under **Subagents** in the model menu); each server with how busy it is
(`1/4 busy, 3 done`), whether it takes subagents, which model they use there and whether it is for interactive use only;
whether a server was asked to slow down (*asked to slow down: 2 at a time for now*) and until when it rests (*no
new subagents until 14:32*); the models not used for subagents, with how to add one; and where the running ones
are (*Running now (Spark 2 ×2 · waiting)*).

The main agent is told which servers are private. Servers that aren't private must not receive
sensitive data: the agent describes their tasks in general terms, and sets `sensitive: true` on `agent`
or `delegate` when a task needs the real details — that task then runs only on a private server (your own
hardware, Guardian, Bedrock in your account; the chat's own model when it is private and may take
subagents); with none free, the agent is told to do it itself or rewrite the task without them.

### Subagents stay out of each other's way

- **Agents name their files.** `agent` and each `delegate` task take `files`: files, folders or globs such as
  `src\api.ts`, `docs\` or `src\ui\**`, compared as Windows compares paths (either slash, any case). Those files
  are kept for that subagent until it finishes, and a file a subagent starts to change is its own until it ends,
  also when it moves to another server. The rule holds in every chat working in that folder, the chat's own
  agent included: anyone else who tries to write such a file is told who has it (*src\api.ts is being changed by
  another agent, “API layer”*), and a subagent is told to do the rest of its task first. Reading is always
  allowed. An agent that can only read (`explore`, `plan`, `review`) keeps no files, and a task that names the
  whole project keeps only what it begins to change. Each subagent is told which other agents are at work, on
  what and with which files, and which files are kept for it.
- **Whole-folder git commands are refused while others work.** While others are at work in the folder, a subagent
  can't run git commands that change the whole folder — switching branches, `git stash`, `git reset`, `git pull`,
  `git commit -a`, `git add -A` — and is told to leave them to the main agent and name its own files
  (`git add <file>`). The chat's own agent can't run the ones that throw work away (`git reset --hard`,
  `git checkout -- .`, `git clean -f`) while its own or another chat's subagents are busy there. Commands are read as
  PowerShell, cmd or bash write them, also inside `pwsh -c`, `cmd /c` and `bash -c`, and `process_start` is checked
  the same way.
- **No silent overwrites.** A whole file a finished subagent worked on isn't written over until the agent has
  opened it with `read_file` (or `read_many_files`).
- **`delegate` puts tasks in order.** Tasks that name the same file run one after the other. A task that needs
  another's result names it in `after` (`"after": [1]`, the first task being 1): it starts when that one is done
  and is given its report, and is skipped if none of the tasks it waits for gets done. Tasks that wait for each
  other in a circle are refused before anything starts. The rest run side by side.
- **Reports list files.** A subagent's report ends with **Files changed:** and, for files another agent had at
  the time, **Not changed, because another agent had them at the time: …**. `delegate` lists each task's files
  and ends with a **Left for you** section, and `agent_status`, `agent_stop` and the message when a background
  agent finishes say the same.
- **Background agents** have their files from the moment they start; `agent_stop` waits up to 3 seconds for the
  agent to finish its step and give them back.

### A provider that says "slow down" is listened to

When a service answers "slow down" (a 429, or a 503 with Retry-After):

- It gets no new subagent until it has rested, and a subagent that waits for it says until when (*waiting until
  14:32: the provider asked to slow down*). This also holds for a chat's own model that heard it on the chat's
  own request.
- After the rest it gets half as many subagents at a time as before, and one more for each that finishes and for
  each quiet minute.
- A subagent that could move to another server doesn't sit out a long wait (more than 2 minutes): it moves. A
  server that only rests is waited for rather than one that is down.
- On a server with few request slots (**Requests at a time**), the chat you are talking to is answered before
  its subagents; a subagent still gets its turn after at most 4 others go ahead of it.
- A free slot goes to the chat with the fewest subagents at work on that server, then to the task that has waited
  longest.

### Sensitive data

**Mask sensitive data before sending it to models that aren't private** (on by default, in **Settings ›
AI Models › Sensitive data**, folded under the model list: its heading says *Masked for models that aren't
private* or *Not masked*, and a click opens it). Before a request leaves this PC for a model that isn't private, Vision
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
  after `re:` (they are saved encrypted for your Windows account, not in plain text, 500 ms after you stop
  typing, when you leave the box or when you close Settings). Values in the
  Credentials Vault, and the ElevenLabs and Meshy keys (see *Integrations*), are always masked, even with the
  switch off.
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

**A subscription or API plan — GLM, Kimi, Qwen, DeepSeek, OpenAI, Anthropic** on the wizard's first page (the card
also names Fireworks AI and DigitalOcean), or **Settings › AI Models › Add › Subscription plan…**, walks through
connecting one:

| Plan | Models and notes |
|---|---|
| Z.ai (GLM) | One provider, four endpoints: Coding Plan, General API, and both in China (BigModel). `glm-5.4` (recommended: 1M context, 128K output, reads images), `glm-5.3`, `glm-5.2`, `glm-5.1`, `glm-5`, `glm-4.7`, `glm-4.6`, `glm-5.3-flash`. A Coding Plan key works only on the Coding Plan endpoint; if a key is on the wrong one, the check says which endpoint it belongs to and switches with one click. A China Coding Plan key comes from **Coding Plan ▸ Personal (or Team)** at bigmodel.cn. Also in **Settings › AI Models › Add › Z.ai (GLM)…**, with an endpoint picker and a **Test** button. |
| Kimi Code (subscription) | Overseas or China, with a **Plus, Pro, Max or Ultra** membership (below). `k3.1-pro` (K3.1 Pro: 256K on Plus, 1M from Pro up), `kimi-for-coding` (K2.8) and, from Pro up, `k3.1-pro-highspeed` and `kimi-for-coding-highspeed`. Also its own card on the wizard's first page and **Add › Kimi Code (Plus, Pro, Max or Ultra)…**. Keys come from the Kimi Code console (**API Keys**, up to 5). Vision tells Kimi who is calling (`Vision/<version> (Windows)`) and never poses as another tool; if Kimi refuses that, the guide suggests the Moonshot API. |
| Moonshot (Kimi) — pay-as-you-go API | What `/models` lists; `kimi-k3.1-pro` recommended, then `kimi-k3.1-pro-highspeed`, `kimi-k3`. Keys come from platform.kimi.ai (platform.moonshot.cn in China) and work only in their region. K3.1 Pro unlocks once the account has topped up at least $1. |
| DeepSeek API | What `/models` lists; `deepseek-v4-pro` (1M context, text) recommended, then `deepseek-flash` (V4.1 Flash, 1M, reads images). Also its own card on the wizard's first page and **Add › DeepSeek…**. |
| OpenAI API | What `/models` lists, the newest `gpt-*` chat model recommended. A ChatGPT Plus or Pro subscription doesn't include API access — the API is billed separately. |
| Qwen — Alibaba Cloud Coding Plan | International or China. `qwen3.7-plus`, `qwen3.6-plus`, `qwen3.5-plus`, `kimi-k2.5`, `glm-5`, `MiniMax-M2.5`. Keys start with `sk-sp-`. |
| Qwen — Alibaba Cloud Token Plan | `qwen4-max` (recommended), `qwen3.8-max`, `qwen3.8-flash`, `qwen3.7-plus`, `glm-5.4`, `deepseek-v4-pro`. Monthly credits (Lite $6, Essential $10, Standard $18, Pro $43). The key also starts with `sk-sp-` and comes from **Token Plan ▸ Personal**. |
| Qwen — Model Studio pay-as-you-go | International or China; what `/models` lists, `qwen3.7-plus` first. |
| Fireworks AI — pay-as-you-go API | `https://api.fireworks.ai/inference/v1`, a key starting `fw_` from app.fireworks.ai ▸ **API Keys**. What `/models` lists; `accounts/fireworks/models/glm-5p3` recommended, then `kimi-k3p1-pro`, `kimi-k3`, `deepseek-v4p1-flash-1214`, `glm-5p3-flash`, `minimax-m3p1-flash`, `minimax-m3`, `qwen4-max`. Thinking is *Off*, *Low*, *Medium* or *High* (*Max* asks for High, *Off* sends nothing; Kimi K3.1 Pro has no *Off*, which asks for Low). A Fire Pass key (`fpk_…`) works only on Fire Pass's own route, and the guide says so. |
| DigitalOcean — Gradient AI serverless inference | `https://inference.do-ai.run/v1`, a *model access key* (usually `sk-do-…`) from **Serverless Inference ▸ Model Access Keys**; a key limited to some models lists only those. What `/models` lists; `glm-5.3` recommended, then `kimi-k3`, `deepseek-v4.1-flash`, `qwen3.8-max`, `openai-gpt-oss-120b`. Two DigitalOcean routes count as two servers for subagents, not one machine. |
| Anthropic API (Claude, with an API key) | `claude-opus-5-5` (recommended), `claude-fable-5-1`, `claude-sonnet-5-5`, `claude-haiku-5-5` — what the key's `/v1/models` lists. Also its own card and **Add › Anthropic API (key)…**. |

Pick the plan and region; the guide shows where to get the key, step by step (with a button to open the page, and
a **Subscribe** button where the plan or region has its own subscribe page), checks the key you paste — saying
what's wrong when it isn't accepted: the wrong region or endpoint, a key for another plan (a Fire Pass key on
Fireworks, a Coding Plan or Token Plan key on Model Studio pay-as-you-go), a plan that doesn't allow this app, a
usage limit, an empty balance (402) — lets you pick the model (the recommended one first), asks how Vision should
use it (primary, subagent, backup, or just add it), saves the route and says hello through it. The key goes to
Windows Credential Manager. Plans are online services, so they aren't private: Vision masks sensitive data before
sending (*Sensitive data*, above).

A plan that lists its models offers what its `/models` serves today: the plan's own models first, in its order,
then the rest by name. Embedding, reranking, speech and image models (Fireworks AI and DigitalOcean list them) are
left out. The context gauge knows the window of every model in the table, even for a route typed by hand.

Alibaba allows the **Qwen Coding Plan and Token Plan** only for interactive use, so their routes are marked
**Interactive use only (plan terms)** (a switch in the route editor, for any route): while one is a chat's model,
that chat's task list won't start (or stops before its next task) and a `/goal` doesn't carry on by itself — pick
another model for the chat for unattended work — and unattended work never falls back to it as a backup or sends
subagents to it. Chats, the subagents they start, and prompts you queue with *Add to tasks* are fine. Both plans'
keys start with `sk-sp-` but work only on their own plan's address.

- **GLM-5.4 and GLM-5.3 always think.** Vision never asks them not to: the thinking menu maps to their `low` /
  `high` / `max`, and *Off* asks for the least. On Z.ai's own API Vision also sends `thinking: {"type": "enabled",
  "clear_thinking": false}`, which keeps the earlier reasoning in play.
- **The GLM Coding Plan names the coding tools it may be used in, and Vision isn't one of them.** Z.ai may restrict
  the plan's benefits when it's used here, and repeated violations can close the account; the guide says so. The
  General API works with any app. Off-peak use (outside 14:00–18:00 China time on weekdays) counts half.
- **Kimi K3.1 Pro always thinks**, and refuses a request that switches thinking off, so no host's thinking menu offers
  *Off* for it — Kimi Code, Moonshot, Fireworks, another service or a server you run. Vision sends only how hard: `low`,
  `high` or `max` (Fireworks: `low`, `medium` or `high`), and *Off* asks for `low`. On Kimi Code and on Moonshot it also
  sets its own temperature.
- **Reasoning goes back where it's asked for.** DeepSeek, Kimi, Moonshot, Z.ai and Fireworks want each turn's
  reasoning sent back with the turns that follow; Vision keeps it with the turn (also when a server answers with
  plain JSON instead of a stream) and shows it under **Thinking…** as it arrives. A turn that no longer has its
  reasoning (rebuilt after compaction, or answered by another model) goes to DeepSeek and Kimi with the short
  stand-in they require; Z.ai and Fireworks get none unless their own refusal asks for one, which Vision then
  remembers for that server and model.
- **DeepSeek** sells no subscription or coding plan: its pay-as-you-go API is the official way in, at half price
  off-peak (outside 01:00–04:00 and 06:00–10:00 UTC on weekdays, and all weekend); the guide gives both models' prices
  per million tokens, and where to look up today's. The thinking menu maps to its
  switch and effort: *Off* sends `thinking: {"type": "disabled"}`, *Low* / *High* / *Max* send `"enabled"` with
  `reasoning_effort` `low` / `high` / `max` (*Medium* is `high`, as DeepSeek maps it). If DeepSeek still asks for
  reasoning a chat no longer has, that one turn runs without thinking and the chat says so. A key it refuses, an
  empty balance (402) and its rate limit are said in plain words, and only the last is retried. DeepSeek's servers
  are in China — the route starts out not private, so the shield masks before sending.
- **Anthropic API (key)** talks to Claude on the Messages API directly: streaming, tools, images, PDFs (up to 20 MB of
  pictures and PDFs per request, the message being sent first — past that one goes as its text), extended thinking
  (adaptive with summaries; Opus 5.5's *Off* is its lowest effort, Sonnet 5.5's is `between_tools`), prompt caching
  (after the system prompt, the tools and the conversation) and Anthropic's server-side fallback (a declined request
  moves to the model Anthropic recommends, with a line saying so). A request Claude declines is said in Anthropic's
  words. A Claude Pro or Max subscription isn't an API key — the guide says so if you paste a subscription token.

**Kimi Code asks which membership you have**, right under its card, with what each costs and gives:

| Membership | International | China | What it gives |
|---|---|---|---|
| Plus | $19 a month | ¥99 a month | K3.1 Pro with a 256K window, and K2.8 |
| Pro | $39 | ¥199 | K3.1 Pro with a 1M window, K2.8 and the HighSpeed models; twice Plus's quota |
| Max | $99 | ¥699 | The same models as Pro; 5 times Plus's quota (7 times in China) |
| Ultra | $199 | ¥1,399 | The same models as Pro; 10 times Plus's quota (14 times in China) |

(Prices as Kimi listed them in December 2026, paid monthly; paid yearly they are about a fifth lower.) The guide offers
the models your membership includes and sets the context window it gets. On one of Kimi's older plans, pick Plus for
Andante or Moderato and Pro for anything above; Andante has no K3.1 Pro, which the key check notices, and the guide goes
on with `kimi-for-coding`. The route keeps the membership, and its row in
**Settings › AI Models** shows it. To set it on a route you already have, or after an upgrade, open **Edit…** and pick
it under **Membership**: the context window follows, unless you had typed one of your own. A route without a membership
works as before. When Kimi refuses a chat for being longer than the membership allows, Vision summarizes it and carries
on.

**Routes on retired models move when Vision starts.** A saved route at a plan's own address whose model the service
has retired moves to the replacement. It keeps its key, stays the primary if it was, and its projects' next chats and
the chats already on it follow it. A context window that was set stays as it was (a `k3-256k` route keeps its 256K); a
route without one gets the new model's — except on Kimi Code, where that depends on your membership, so the server's
own figure counts. If a route with the same name is already on the replacement, the moved one gets a number ("Kimi
Code (subscription) 2"). The banner says which routes moved, once: until you have seen it, it comes back at the next start.

| Plan | Retired model | Moves to |
|---|---|---|
| Kimi Code | `k3`, `k3-256k` (retire on 18 December 2026) | `k3.1-pro` |
| Moonshot | `kimi-k2.7-code` | `kimi-k3.1-pro` |
| Qwen Coding Plan | `qwen3-coder-plus`, `qwen3-coder-next` | `qwen3.7-plus` |
| Fireworks | `gpt-oss-120b` | `glm-5p3-flash` |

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

### The chat

**Chat** (Ctrl+1) — the transcript reads like a conversation. Every run of tool calls the agent has finished folds
into one quiet grey line that says what the calls did (*Ran 2 commands, edited 3 files, 1 failed ›*): click it to see
each call — its glyph (red only when it failed), what it worked on and the headline of its result — and click a call
for its full output, in a box of its own. A skill the agent uses (*Using the pdf skill*) and a call that captured
pictures or recorded a video keep a row of their own. The agent's to-do list is one line too, *To-do list · 3 of 7
steps done ›*, and each step it ticks off leaves a line, *✓ Step 2 of 7: Add the option* (see *A plan that keeps
up*). The turn's last answer shows its time and **Read Aloud**; the replies written along the way show them in their
top row only when you point at them, in space kept for them so the rows below never move, and **Copy** shows on any
message you point at. Markdown renders with headings, code blocks (with copy), lists, quotes and tables.

**The chat holds still while the agent works.** A call that is still running isn't drawn. Instead, one steady line
under the transcript says what the agent is doing for the whole run — *Run dotnet test · 2m 10s*, *Waiting for the
mouse…*, *Writing…* while a reply streams in, *Thinking… 12s*, the retry countdown, *Working…* — with *· model quiet
for 45s* once nothing has come from the model for 30 seconds. It doesn't disappear and come back each time the agent
switches between writing and tools. The newest lines of the model's reasoning show under it in a space three lines
tall from the first word, so the end of the chat doesn't creep down as the agent thinks; longer reasoning shows its
last three lines.

**Times, and what a turn took.** Every message — yours, the agent's, and the app's notices — shows the date and time
it was sent on this PC's clock, in your Windows date and time format (hover it for the full date and UTC offset); a
message from an older log without a time shows none rather than a made-up date. A change of time zone or regional
format takes effect at once. Hover a chat in the sidebar for its full title and when it started. When a turn
finishes, a small line under its last answer says what it took — *412 tokens · 38.2 tok/s · first token 0.8s ·
12.4s*: the output tokens (the server's own count; a `~` marks an estimate from the text), the decode speed (from the
first streamed token to the end of each reply, so time spent in tools doesn't drag it down), the time to the first
token and the time for the whole turn. A turn answered by Claude Code has the same line, from what Claude Code reports
as it works; a figure it gives nothing for is left out. Under a finished turn, while the chat is idle, one quiet line
says what the turn left: **4 files changed ›** (the files as chips — click one to open it, right-click to reveal it,
copy its path or mention it), **Review** (the Changed Files panel) and **12 prompts ›** (the Prompts panel).

**The composer.** **Enter** sends, **Shift+Enter** adds a line. **While the agent works the composer stays open**:
Enter sends into the running turn and the model reads it at its next step (the bubble is faint and says *Sent while
working — read at the agent's next step*, then *Read by the agent*; a message it read is kept as part of that turn,
also after a relaunch); **Ctrl+Enter** puts what you typed on the chat's task list instead. **Ctrl+Up / Ctrl+Down**
(or `Alt+Up`/`Alt+Down`) walk the prompts sent before — this chat's first, then every other chat's, newest first,
each text once — with a line saying where you are; past the newest, what you were typing comes back, and typing over
one keeps it. Under the composer: the chat's permission preset as an icon (tinted only for *Plan only* and *Full
access*), the model menu (with switching on each Spark Swapper box), thinking level, skills, and a live context gauge
whose tooltip ends with the last turn's tokens. Typing **/** lists the commands at once and adds your skills as soon
as they are read. The bars above the composer — the goal, an unfinished goal to resume, the step of the plan the agent
is on, an offer to show the work, background agents, a Spark Swapper switch, the worktree, voice input, the prompt you
are recalling — share one look, and one that wants your attention has a faint tint.

**Asking how it's going.** If the agent hasn't read your message within about 3 seconds (15 when it is in the middle
of writing an answer), the chat's own model answers it right away, just under your message, from what the run has
done so far: the prompt, the to-do list, the steps since, and the command running now. That request has no tools and
goes through the same sensitive-data shield as the chat's turns. A question about the work (*how's it going?*, *did
the tests pass?*) is answered there and goes no further, so the agent isn't interrupted; a change (*and update the
README*) gets a one-line acknowledgement and still reaches the agent at its next step. A message with files or
pictures always goes to the agent. During a task-list run or a compaction, which take no messages, a question gets
its answer and a change goes on the chat's task list. Commands (`/goal`, `/compact`, …) wait until the agent is done.

**Stopping.** **Stop** (Ctrl+., **Session › Stop Turn**, the composer's Stop, or the chat's row in Active Agents)
stops the agent; the button shows a stopwatch while the run winds down. If a chat is still stopping 10 seconds later,
the button becomes a red **Force Stop** (also on the chat's right-click menu in the sidebar): the chat lets go at once,
the model starts fresh and re-reads the conversation, and whatever was stuck can't write into the chat any more. A
task-list task it stops goes back in line and the list pauses; on a task-list task or an automation, Force Stop also
ends the programs it started with `process_start`. What you sent into a turn that the agent never read isn't lost:
after a turn that ended by itself it goes as the next prompt; after Stop, Force Stop or an error it goes back into the
box (*Not sent — the agent stopped before reading it. It is back in the box.*) and waits there until you open the
chat, even across a restart. A failed turn has **Try Again** (the same prompt, with its pictures) and **Edit and
Resend** under its error.

**Attachments** are read by Vision, not handed to the model server as files (which no self-hosted server takes): text
and code as they are, PDFs page by page, Word, PowerPoint, Excel, OpenDocument and Rich Text from their contents, and
pictures and scanned pages with Windows' own OCR where Windows has a language for it. Everything waiting to go out
sits above the prompt as **cards** in one row that scrolls sideways: a picture as a 64 px thumbnail, a file with a
tile for its type and what will be sent — *report.pdf · PDF · 42 pages · sent as text*, *sent as image*, *sent as 3
page images*, *sent as text (OCR)* — and the sent message shows the same cards under its bubble. **×** (or **Delete**)
removes a card; click a picture to enlarge it or a file to open it (a program, script, installer or shortcut is never
run from a card: Explorer shows it instead); right-click for **Enlarge**, **Copy Image**, **Save Image…**, **Open**,
**Reveal in Explorer**, **Copy Path** and **Remove**. Every picture in the chat, tool screenshots included, has **Save
Image…**; a tool card and its **Copy Image** get the full capture, not the 1,600 px copy made for the model, and show
what was captured even when the model can't take pictures. A model that takes images gets pictures (scaled to at most
2,048 px); one that doesn't gets their text, and a server that turns a picture down is asked again with the text.
Bedrock keeps a short PDF as a document. A file longer than a quarter of the model's context window goes as a contents
list and its first parts; the rest is saved with the chat (`%APPDATA%\Vision\attachments`) and the model reads it with
the `read_attachment` tool. A paste of more than 400 lines or 20,000 characters becomes a *Pasted text · 10,214 lines
· 412 KB* card instead of text in the box (the pencil views and edits it), and a very long message in an older chat
shows its first 40 lines, with *Show more* and *Show all* (in a window).

**Paste and drop.** **Ctrl+V**, **Shift+Insert**, the right-click **Paste** and dropping onto the prompt follow one
rule: files always win; a picture wins over the clipboard's text only when there is no text or the text is a single
web or data address (a browser's *Copy Image*); otherwise the text wins, so Excel cells or a Word paragraph paste as
their words, not as a picture of them. **Settings › General › Paste pictures and long text into the prompt** turns
picture pasting off.

**Linked files and folders** go by their path, not their contents: a dropped folder, files dropped with
**Alt** held, a file too large to attach, a paste of several full paths (Explorer's *Copy as path*) and
*Mention in Chat* in the code view. Each shows as a card — a folder or file tile, its name and its size (or *Folder*,
or *Not found*), the whole path in its tooltip (click it to reveal it in Explorer) — while the prompt itself ends with
each one's full absolute path (`@C:\src\app\`, one per line; a path already in the text is never written twice). So
the model reads absolute paths, and a prompt recalled as text shows them in full.

**Recalled prompts and drafts.** A prompt brought back into the box (Ctrl+Up, Up in an empty box, **Edit and
Resend**, a draft after a relaunch) brings back its pictures and files: each one a prompt carried is kept with its
chat (`%APPDATA%\Vision\attachments\<chat>\images` and `…\files`) and comes back as a line — `Attached image:
C:\…\shot.png` or `@C:\…\report.pdf` — shown above the prompt as a **dashed card**. On sending, or adding to tasks,
each named picture still on disk goes as a picture again, and so does a kept document the agent couldn't read by its
path (a PDF, a Word, PowerPoint, Excel or OpenDocument file); any other file line only names the file. One that can't
go goes as plain text, and the chat says why: not found, over 25 MB, or not readable. Leave the chat before they have
been read (a long scan sent into a running turn takes a while) and the prompt stays in its box; the chat says so.
**Unsent drafts are kept**, per chat and, for new chats, per mode and project. See *New chats and unsent text*.

**Following the newest output.** The transcript follows a streaming reply until you scroll up yourself (wheel,
scrollbar, keys, or dragging a selection past its edge); a nudge of less than about 32 pixels springs back. Opening a
tool line, a plan or **Show more** near the end, with the mouse or the keyboard, keeps what you opened in place; a click
that opens nothing leaves it following. While it isn't following, a **Jump to latest** pill floats over the bottom
(*Jump to end* when the chat is idle, *Jump to latest · Run dotnet test* while a tool runs). Sending, steering,
**Add to tasks** or a starter suggestion goes back to the end; messages the app sends by itself (a `/goal` round, a
queued task starting) leave you where you are.

**Chats never open blank.** Sometimes the transcript is following the end of the chat but that end hasn't been laid
out, for example when a chat is opened just as its messages arrive from disk. Vision then rebuilds the transcript's
rows, as when the chat is first opened, and shows the last message. It tries up to three times in a row; after that it
leaves the transcript alone until the end comes into view again, you send a message, you click **Jump to latest** or
you open another chat. Nothing is rebuilt while you are reading further up.

**Long chats** are paged by line: a run of tool calls folded into one line counts once, so a chat opens on its newest
50 lines (a page stops at 600 messages and tool calls), with **Load earlier messages · 1,950 earlier** above them —
scrolling to within a screenful of the top loads the page before, and the message you were reading stays where it was
on screen. Far back in a chat (or after jumping to an old message), **Load newer messages** and **Jump to latest** sit
at the bottom; scrolling down brings the newer pages back. A chat file of 192 KB or more is read in the background
(**Loading…**) when you open it. A very long message — a 10,000-line paste, a huge tool output — shows its first lines
and **Show more · 10,174 more lines**; opened, anything past 800 lines is read in a box of its own height (the wheel
scrolls it, then the chat), so no single message can make the window slow or hard to scroll. **Ctrl+F** finds text
anywhere in the chat, loaded or not, tool calls included, and jumps to each match (Enter for older, Shift+Enter for
newer).

**Copy** any message: hover it for its **Copy** button, right-click it for *Copy prompt* / *Copy reply*, or
click into it and press **Ctrl+C** with nothing selected. A prompt is copied whole, as you sent it (with the
text of a large paste it carried), even while the chat shows only its first lines; the button says *Copied*.

**Chat titles keep up with the chat.** A new chat shows the first line of your first message as its title; when the
first reply comes in, the chat's own model names it in a few words, and as the work moves on it is asked again
(straight after a turn that changed files, finished a `/goal` or ticked off its plan's last step, otherwise at most
every three turns and ten minutes) and keeps the name or gives a new one. The request is tiny (no tools, no thinking,
24 tokens), goes through the chat's sensitive-data shield, waits until the chat has been idle for a few seconds and
stops if you send. Only titles Vision gave are ever changed: **Rename…** (F2, or right-click a chat) sets one that
stays, and **Rename with AI** names the chat now and lets the title keep up again. Automation chats and chats another
app started keep their own titles. **Settings › General › Chats › Name chats**: **Off**, **From the first reply**, or
**Keep up with the chat** (the default).

**Chats without a project** (File › New Chat Without a Project, Ctrl+Shift+N, or the chat button in the
sidebar — even while a folder is open) are regular conversations: the model is told no project folder
is needed and answers directly, using the web, your skills and long-term memory when they help. Your own
instruction files, skills and plugins apply; a project's don't. When something needs files or
commands, the chat works in a scratch folder of its own, `%APPDATA%\Vision\Chats\<chat id>` — made on
first use, treated by the permission preset like a project folder, and moved to the Recycle Bin when the
chat is deleted. Its task list runs in the chat too, so its tasks work in that folder. Its first screen
offers openers like *Explain something simply* or *Summarise a web page* (and your skills), with a link
to open a folder for code.

### New chats and unsent text

**A new chat you do nothing in doesn't stay.** It goes when you leave it: for another chat, for Agent mode, or for
another project. Opening a folder counts, and so does **File › Close Folder**, which puts a new chat without a project
in its place. Pressing **New Chat** (Ctrl+N) again keeps the chat you have; so do **New Chat Without a Project**
(Ctrl+Shift+N) and **File › New Agent Thread** when a new one of their kind is on screen. Empty "New chat" rows from
earlier are cleared away at the next launch, in the background; the chat on screen stays, with what you had typed in
it. Anything done in a chat keeps it: a message, a goal or a task on its list; a name you gave it or a folder you
added; a worktree, its own skills or `/git-sync off`; a file in its own folder (`%APPDATA%\Vision\Chats\<chat>`). So
does a chat whose file can't be read. Chats that go are deleted the usual way: whatever they started stops, and there
is nothing in them to lose.

Chat and Code mode list the same chats, so moving between them keeps the chat on screen. Coming back from Agent mode
(the **Chat** button, Ctrl+1 or Ctrl+2) opens the chat you left; if you left a new one, it opens a new one (in Chat
mode, one without a project if that is what you left). A new Agent mode thread you never used goes too, and **Agent**
(Ctrl+3) starts a fresh one in its place; with a thread already on screen, **Agent** stays on it.

**What you typed is kept without the chat.** Each chat keeps its own unsent text. In a new chat the text belongs to
where you typed it — the mode (a Chat mode conversation, a Code mode chat or an Agent thread) and the project — and is
there again in your next new chat in that mode and project, after a relaunch too. It never shows up in another
project. A worktree the app made counts as its repository, but **New Chat in a Worktree…** starts with a box of its
own. Pictures, files and folders wait with the text; after a relaunch they are lines with their paths
(`Attached image: C:\…`, `@C:\…`), shown as cards above the prompt. A new chat's pictures are kept with the box it
shares (`%APPDATA%\Vision\attachments\newchats-…`), not with the chat, so they are still there after the chat has gone.
Unsent text is saved to `%APPDATA%\Vision\drafts` a moment after you stop typing, when you switch chats and when you
quit, so a crash loses next to nothing. When you look through earlier prompts (Ctrl+Up), what you had typed is what's
kept, not the old prompt on screen. A chat you archive keeps its unsent text, and any message handed back to it, for
when you restore it.

**The eraser** beside **Send** wipes the box clean in one click: text, pictures, files, folders and the saved copy. It
shows whenever something is in the box. **Session › Clear Prompt** (Ctrl+Alt+Backspace) does the same, and **Ctrl+Z**
in the prompt brings the text back.

### Code mode

**Code** (Ctrl+2) — the chat is the main view, with a project status bar above it: the project, its
branch, what the agent is doing (the step it is on, waiting for permission or an answer, how far through
its plan) and the files it changed, and switches for **Files**, **Editor**, **Terminal** and **Chat only**
(Ctrl+Shift+F hides all three; again brings them back). Opening a file shows the editor in the centre with
the chat beside it; closing the last one gives the centre back to the chat (Ctrl+Shift+D toggles the
editor). The terminal runs under both.

- **File tree** — lazy, filterable (Ctrl+P), live-updating as the agent or a build writes files. Folders are read in
  the background, so a large project or a folder on a slow network share never freezes the window.
  Right-click to open, reveal in Explorer, rename, create, delete (to the Recycle Bin), open a
  terminal there, or mention the file in the chat (linked by its full path).
- **Editor** — tabbed, with syntax colours, line numbers, find/replace (Ctrl+F / Ctrl+H), and a
  remembered position per file. Files keep their line endings (CRLF or LF) and byte-order mark. When
  the agent rewrites a file you have open, a clean tab just follows it; a tab with unsaved edits
  shows **Reload from Disk** / **Keep Mine** instead of being overwritten.
- **Terminal** (Ctrl+\`) — real shells on ConPTY (PowerShell by default; Windows PowerShell, cmd,
  Git Bash or any command line in Settings), with colour, the alternate screen, and scrollback.
  Ctrl+Shift+C / Ctrl+Shift+V copy and paste; Ctrl+C copies when text is selected. When the shell ends by itself
  (`exit`), the tab shows *[process exited with code N]*.

Open tabs, the terminal panel and which panes show are remembered per project. Selecting a chat from another project
switches the open project, but code mode follows only while it is on screen; otherwise it keeps its editors and
terminals (dev servers included) until you switch to it, and asks before dropping unsaved edits.

**F1** lists the keyboard shortcuts. Among them: **Ctrl+Shift+G** Changed Files, **Ctrl+Alt+T** Color Theme,
**Ctrl+Shift+Space** voice input, **Ctrl+Shift+.** stop all, **Ctrl+Alt+Backspace** Clear Prompt (the prompt's text,
pictures, files and folders; **Ctrl+Z** brings the text back), **Ctrl+Shift+J** Knowledge Packs, and
**Ctrl+Alt+Space** the launcher from any app (once it is turned on, see *Launching agents from outside the window*).

### The top bar and the side panels

**The top bar.** There is no Stop button in the top bar any more: **Ctrl+.**, **Session › Stop Turn**, the
composer's Stop, the sidebar row and **Active Agents** stop a turn. The **Prompts**, **Changed files**, **Plan** and
**task list** buttons are highlighted while their panel is open, and the **⋯** button holds **Credentials Vault…**
(Ctrl+Shift+K), **Knowledge Packs…** (Ctrl+Shift+J), **All Prompts…** (Ctrl+Alt+H) and **Chat Archive…**. The
permission button sets the preset for every chat, or moves the one on screen (see *Permissions*), and the sun button
keeps the PC from sleeping (see *Keep computer awake*).

**Task Queue** (Ctrl+Shift+Q, or the list button in the top bar) — a panel on the right for work
that should happen unattended. **Credentials Vault** (Ctrl+Shift+K, or **⋯ › Credentials Vault…** in the top bar) —
the API keys and passwords the agent may use. Both are described below.

**Plan** (Ctrl+Shift+P, or the checklist button at the top right, whose counter shows how many steps
are done) — a panel on the right that lays out what the agent is working through in the chat you're
looking at: what it is doing right now, the goal it is on, the steps of its plan ticked off as it
goes, a plan proposed in *Plan only* mode, and the subagents it has running and which model server each
is on. It reads the agent's `todo_write` list, or a plan written in a reply ("Here's my plan: 1. …
2. … 3. …"), and its heading says how the plan stands (*3 of 7 steps done*) or how it ended (*All 7 steps done*,
*Ended with 2 of 7 steps open*). It opens by itself the first time a chat lays out a plan in a turn that shows its plan
card; a checkbox at the bottom (**Show when the agent makes a plan**) turns that off. In the transcript the list is one
line, *To-do list · 3 of 7 steps done ›*, and while the agent works a line above the prompt box names the step it is on
(see *A plan that keeps up*, below).

**The turn card.** A question or a small task is simply answered. Planned work — the agent lays out steps (a to-do
list of more than one item, a proposed plan, a plan in prose), and always a `/goal` or a task-list task — gets a card
under the newest message that runs *Planning → Execution → Validation → Results*: the phases (the one in progress
pulses), the runtime against an estimate learned from how long the same kind of work took before on this PC (and
across your organization when you are signed in to Guardian), the plan's draft while it is written, what the agent is
doing step by step (newest first, in a box that scrolls), and at the end *Completed with results*, *Completed*,
*Finished with issues* or, when steps of its plan were left open, *Ended with 2 steps open*, how long it took against
the estimate, and the evidence: the checks it ran (*Ran dotnet test*), the files it changed, its closing summary.
**Settings › General › How the agent answers › Planning** offers **Automatic** (the default), **Always plan** (every
turn shows the card) and **Just talk** (no card, except for a `/goal` or a task-list task). The phases still run under
every turn, timing it and filling the Prompts timeline and the Tasks panel's **Now** card. A `/goal` or a task that
says it is done while its own closing words report a failure is sent back to fix it and check again — as often as it
takes, unless two attempts in a row make no progress on the same failure.

**Prompts** (Ctrl+Shift+H, the history button in the top bar, or the *Prompts* tab beside *Tasks*) —
every prompt sent in the chat, newest first under day headings: how it ended, how long it took against its
estimate, attempts, the model and route it ran on, and its evidence. Search it; select one to **Copy** it,
**Add to composer** (quoted with how it ended, and with the pictures and files it carried), **Jump to it** in the
transcript, or open its **Results**.
**All prompts** (Ctrl+Alt+H, or *Session › All Prompts…*) searches every chat on this PC (the newest 2,000 matches);
double-click one to open it in its chat.

**Changed Files** (Ctrl+Shift+G, the document button in the top bar, **View › Changed Files (this chat's)**, or the
*Files* tab beside *Tasks* and *Prompts*) — every file the chat's agent or its subagents created, edited or deleted
(see *Subagent servers*), for the **Latest prompt** or the **Whole chat**. Each row shows **A**, **M** or **D**, the
name, its folder and the lines added and removed, under a total (*4 files · +120 −35*), most recently touched first.
It comes from the turns' checkpoints (what `/rewind` puts back), which hold each file as it was before and after,
whichever tool, command or subagent changed it: a file that was changed and changed back isn't listed, nor is what you
have rewound. For work no checkpoint has (they are kept for 30 days), the list is worked out from the agent's tool calls
(`write_file`, `edit`, a plugin's `apply_patch`, Claude Code's Write, Edit and MultiEdit) and from commands that plainly
change files in the agent's shell — PowerShell's `Remove-Item`, `Move-Item`, `Set-Content`, `Out-File`, `>` and the like
(not with `-WhatIf`), cmd's `del`, `move`, `copy`, Git Bash's `rm`, `mv`, `sed -i`, and `git rm` / `git mv`; what a
script changes, and paths with wildcards or variables, neither can always tell. Click a row (or press **Enter** on it) to
open the file; **±** (or **Show Diff**) shows what the chat changed in it, in a git repository or not and committed or
not — without a checkpoint, `git diff` against the last commit; right-click (or the menu key) for **Reveal in Explorer**
and **Copy Path**. The list is kept with the chat.

**Background activity** (Ctrl+Shift+A, or the bolt in the top bar, which counts what is working) — what
every agent is doing, grouped by chat: each main agent, subagent, background agent and task list, what it
was given (the goal, the prompt, the plan step), the model and route it runs on and why there (*tried
first: Spark 2: didn't answer*), its status, time, tokens and current step (and *no activity for 3 min* in amber
when the model has gone quiet), with **Log**, **Open its chat** and **Stop**. **Stop all** is at the top and each
model server's load at the bottom. The Plan panel lists the subagents working each step (*↳ Write tests · qwen3-coder
on Spark 2*): the step the `agent` (or `delegate`) call names with `step` (its number in the plan or its text), else
the open step whose words match the subagent's task best — and none, rather than a wrong one, when two steps match
it equally.

### A plan that keeps up

For a long job the agent keeps a plan with `todo_write` and ticks it off as it goes. Once the plan is written, a call
only says what changed, by step number: `{"done":[2],"current":3}` ticks step 2 and starts step 3, and `drop` takes out
steps that aren't needed any more. Each tick leaves a line in the chat: *✓ Step 2 of 5: Add the option*. While the turn
works, a line above the prompt box names the step it is on (*Step 3 of 6: Wire the flag*) and shows how many steps are
done (*3 of 6*). Click it, or press **Ctrl+Shift+P**, to show or hide the Plan panel.

- **How it stands, and how it ended.** While the work goes on, the to-do line says *To-do list · 3 of 6 steps done*.
  When it is over, it says *All 6 steps done* (with a check mark) or *To-do list · Ended with 2 of 6 steps open*, and the
  Plan panel says the same. If steps were left open, the turn card's results are headed *Ended with 2 steps open* in the
  caution colour, with the open steps under **Open in the plan**.
- **Open steps are settled, never ticked for the agent.** If the agent's work gets ahead of its plan, a short note under
  a tool's result reminds it. If a run is about to end with steps open, it is asked once to settle them: tick what is
  done, drop what isn't needed, or do what is left. It isn't asked when its reply asks you something, when a goal is
  blocked, or while background agents are still working. If you said no to part of the work, it only brings the plan up
  to date and does no more of it. Vision never ticks a step for the agent.
- **The plan stays with the chat.** After a restart it is still there, and **continue** goes on from the first step
  that isn't done, also after a question or a picture of the work in between. Asking for other work sets the plan
  aside: once that work has changed files, **continue** is about it, not the plan. A plan the agent wrote but hadn't
  begun waits for your yes, in any words ("looks good, build it"): when your next message gets files changed and the
  agent doesn't update the plan, it is asked whether that work was the plan's.
- **Copy Transcript** (right-click a chat in the sidebar) and **Export as Markdown…** include each tick (*✓ Step 2 of
  5: …*) and the plan as it was left, as a checklist.

### Seeing the work after each iteration

When a message, or a round of a `/goal` or a task-list task, changes something you can see (a page, an app, a game, a
picture), the chat shows how it looks now on a card under the reply: a picture, or a short video when it moves (see
*Videos of what moves*). Usually the agent has already looked at its work, and that picture is used. If it hasn't, it
is asked once before the turn ends to bring the work up and capture it, and it can only use what the chat is already
allowed to do.

- **What counts.** A page, a stylesheet, a WPF/XAML, React or other view, a Godot scene, a picture, slides, a PDF or a
  video was changed, by the agent, a subagent or a command that made the file. Other code counts too if the agent then
  looked at the result. Files it made and then deleted don't count, and neither do tests or files a `git pull` or a
  checkout wrote. A turn that changed nothing visible gets no picture, and the same state isn't shown twice.
- **What a picture of it is.** A window the agent captured by name, a picture file, or a page on this PC or your
  network. A website it only read up on doesn't count, and neither does a page elsewhere that a redirect led to (a
  sign-in page, say).
- **The card** says what it shows (*Screenshot of localhost:3000*, *Video of demo.mp4*): the newest picture of each
  window, page address or picture file, four at most. Click a picture to open it in a window of its own, as large as the
  picture and your screen allow (a full-length page opens as wide as fits and scrolls), with **Copy**, **Save As…** and
  **Actual Size**; click a video to play it, round and round, with **Save…**. Right-click a picture for **Open Image**,
  **Copy Image** and **Save As…**, or a video for **Play**, **Save Video…** and **Show in Explorer**. A picture you asked
  for keeps the size it was captured at; a large one the chat took by itself is kept as a JPEG of at most 2,000 pixels
  on the long side. Pictures and clips are kept with the chat (`%APPDATA%\Vision\attachments\<chat>\images` and
  `…\clips`), so they are still there after a relaunch, and they are deleted with the chat. A Markdown export names each
  one by its path there.
- **Settings › General › Show the work after each iteration**:
  - **Automatically** (the default): the chat shows the picture or video by itself. This uses the chat's model and may
    add a few steps.
  - **Ask**: the chat only offers one above the message box.
  - **Off**: no pictures and no offers. This takes effect at once, even for a turn that is already running.
  - It replaces the **Offer a screenshot when a goal is done** switch of earlier versions. If you had switched that off,
    this setting starts as **Off**.
- **Otherwise it is offered.** When a picture needs your permission (looking at the screen in a chat that may not yet),
  when the agent couldn't take one, or when the setting is **Ask**, a bar above the message box asks **Want to see the
  result?** and gives the reason on one line (*The agent changed index.html.*), with **Take Screenshot**, or **Record
  Video** for something that moves. This happens after ordinary messages too. A finished goal is also offered one when it
  only worked in an app or a web page, or its own words were about something visible. If a background agent makes the
  page only after the goal is done, or the chat makes it while carrying on with what its agents found, the offer comes
  then.
- **Taking it.** The click starts a turn in which the agent opens the finished work the way you would see it — it starts
  the dev server, opens the page, runs the game or the app, or opens a picture it made — captures or records it, tries
  again if the picture is blank or still loading, and says in a sentence or two what it shows. The click gives it
  permission to look at the screen for that one run; once the run ends, or you press **Stop**, it asks as before.
  Commands and the mouse follow the chat's permission preset as always. Git sync waits until your next message, so
  nothing is pushed or pulled before you have seen the picture. If nothing was captured, the offer comes back: *No
  picture was taken. **Take Screenshot** tries again.* (or *No video was taken…*). After a **Stop** it comes back
  without that note. Sending *📸 Take a screenshot of the finished work* while the offer is there (after an error, say)
  takes the screenshot too.
- **How long the offer stays.** It is hidden while background agents are still working and shows again when they
  finish; it stays while the chat carries on by itself with what they found, and through `/compact`. **Not Now**
  dismisses it, and so does your next message or a message you send into the running turn. A goal you resume with
  `/goal-resume` counts the work it did before it was stopped.
- **What it costs.** The picture goes to the chat's model. A run asked to show its work gives up after twelve replies,
  five minutes or a server error, and **Stop** has the same effect: the reply you already had stays the last word. If the
  agent fails twice in a row, it isn't asked again until a picture has been taken. A model that can't see pictures still
  takes one for you, and is told not to judge it.
- A chat in *Plan only* doesn't show the work by itself; it only offers it. A chat on Claude Code gets neither, because
  Claude Code runs its own tools.

### Active Agents, and chats that need you

**Active Agents**, at the top of the sidebar, lists everything working right now, in every mode. Its header counts
what is working; folded (the default, remembered), a red stop button beside it stops everything, after asking.
Unfolded, the work is grouped under **Chats**, **Code Agents**, **Agent Threads**, **Queue & Automations** and
**Subagents & Background**, each row with its model, what it is doing (*Execution · Running edit_file*, *Goal round
3*, *Retrying (attempt 2)*), how long it has run and a stop of its own (a task list's row stops the list and puts its
task back in line). A chat waiting on a permission question shows an orange shield. Click a row to open its chat in
its own mode (see *Opening a chat from another mode*); from the keyboard, **Tab** reaches a row, **Enter** opens its
chat, and the menu key (or a right-click) offers **Open Chat** and its stop. **Stop All…** stops every agent and task
list, after asking (**Ctrl+Shift+.** and **Session › Stop All Agents** stop them at once); **Details…** opens
Background activity.

**Chats that need you** — one with a permission question, or whose turn ended in an error you haven't seen — carry an
amber dot on their icon in the sidebar (point at it for which), and put a count on Vision's taskbar button (*9+*
above nine; the tooltip says *Vision — 2 chats need you*), which flashes once when the first comes up while Vision is
in the background. **The sidebar keeps its order**: working chats first, then the rest newest-first by when their last
turn ended, so a chat working in the background no longer re-sorts the list on every token.

**Quitting** while chats or background agents are working asks first (*2 chats are working and 1 background agent is
working*): **Keep Working** minimizes the window and lets them finish, **Quit** stops them, **Cancel** keeps the
window. Logging off or shutting Windows down doesn't ask. A turn cut off by a quit or a crash says so when Vision opens
again (*Interrupted: … Send “continue” to pick it back up.*), and a task list that resumes by itself says its task is
back in line.

### Opening a chat from another mode

Opening a chat from another mode takes you straight to the mode the chat belongs to, in one step. This applies to
**Active Agents**; **Open its chat** in **Background activity** (Ctrl+Shift+A) and in **Automations**; **File › Search
All Chats…** (Ctrl+Alt+F); **Restore** in the **Chat Archive**; **Open the chat it came from** in **Remembered
Notes…**; and a click on a chat in the sidebar while Agent mode or Automations is showing.

- An Agent thread opens in **Agent** mode (Ctrl+3).
- A chat started in Code mode opens in **Code** mode (Ctrl+2), with the chat panel shown beside its project's files.
- Any other chat opens in **Chat** mode (Ctrl+1).
- From Chat or Code mode, a chat opens where you are, because both modes list the same chats.

Nothing else is opened on the way, and Code mode opens at the chat's own project, not at the project that was open
before it. After a chat opens Agent mode, the **Chat** button takes you back to the chat you were on before. A chat
that ends up selected in a mode that doesn't show it moves to its own mode too: a new chat started while Agent mode is
showing (**New Chat**, Ctrl+N) moves to Chat mode, and an Agent thread selected in Chat mode moves to Agent mode.
Automations stays on screen until you open a chat from it; if the chat behind it is deleted or archived, the next one
takes its place there without leaving Automations.

## Voice

**Voice input.** **Ctrl+Shift+Space**, **Session › Start Voice Input**, or the microphone beside the composer's **+**
types what you say at the caret. Ctrl+Shift+Space types into whichever text box has the focus — the prompt, the code
editor, any field in the window — or into the prompt when none has (opening a chat if none is open); the microphone
always types into the prompt. Words appear as they're heard and are corrected in place as the recognizer settles. A bar
above the prompt pulses while it listens, with a level meter and the time; **Ctrl+Shift+Space** again, **Esc** or the
bar's **Stop** stops it, and so do two minutes without hearing anything and opening another chat. One **Ctrl+Z** takes
the whole dictation out.

Speech is recognized by Microsoft's online speech service (the bar says *Listening (Microsoft's servers)*), or on this
PC when **Settings › General › Voice › Recognize speech on this PC when possible** is on and Windows has a recognizer
for the language picked there (English, French, German, Spanish, Japanese, Chinese). That setting is off at first
because Windows' on-device dictation is much less accurate. Since Microsoft's service hears what you say, voice input
won't start with it in a Sensitive chat. The bar says when no microphone is connected, the microphone is off for
desktop apps, or *Online speech recognition* is off in Windows, and offers **Open Windows Settings**. Windows' own
**Win+H** still works; Vision's is the one that can send:

- **Send when I stop talking** sends after a pause of one to five seconds (two by default).
- **Say “send it” to send** sends when you end with "send it", "send that", "send now" and the like (the command is left
  out of the prompt; "don't send it" doesn't count).

Both are off at first. Either sends what Enter would, pictures and linked files included.

**Reading replies aloud.** The speaker beside a reply's **Copy** button (always shown on a turn's last answer), or
**Read Aloud** on its right-click menu, reads it aloud; click again, **Stop Reading**, **Ctrl+.**, the composer's Stop
or **Session › Stop Speaking** stops it. Code blocks are read as "code block", links as their words, and Markdown is
left out. **Settings › General › Voice › Read replies aloud** reads each reply in the chat on screen when its turn ends
(not one you cut short), and **Reading speed** sets the pace. Replies are read by the Windows voice chosen in Windows'
**Settings › Time & language › Speech**, or by an ElevenLabs voice: save a key in **Settings › Integrations**, choose
**ElevenLabs** under **Voice**, and pick the voice and model (**Refresh Voices** lists them again). Each reply uses one
ElevenLabs character per character of text; if ElevenLabs can't be reached the Windows voice reads instead and the
banner says why, and a Sensitive chat's replies are always read by the Windows voice. The voice and model chosen here
are also what `elevenlabs_speech` uses when the agent doesn't name one.

## Themes

Fifteen colour themes, from calm to unhinged: **Vision** (the default: warm paper by day, warm charcoal by night),
**Paper**, **Graphite**, **Fjord**, **Dune**, **Evergreen**, **Abyss**, **Nightshade**, **Mint Soda**, **Ember**,
**Bubblegum**, **Neon Sunset**, **Phosphor**, **Acid** and **Vapor**. A theme sets the background every window sits
on, the message box and your own messages, the accent (the send button, links, selections, switches and checks — it no
longer follows Windows' accent colour; Vision's is terracotta), and the code editor's and terminal's background. The
louder themes also set the sidebar and side panels, the text colour and the typeface: Mint Soda, Bubblegum and Acid
use rounded letters (Nunito, Varela Round, Quicksand, M PLUS Rounded 1c or Arial Rounded MT Bold, if installed),
Phosphor is monospaced throughout, Vapor uses a serif. Code, commands, paths and tool output stay monospaced in every
theme. On Windows 11 the title bar takes the theme's colours; with high contrast on, Windows' own colours are kept.

**Settings › Themes** shows each theme as a small picture of the app in it, grouped by how wild it gets (one to five
flames); click one to switch, or **Reset to Vision**. **View › Color Theme…** (**Ctrl+Alt+T**, from any Vision window)
opens a quick picker like VS Code's: type to filter (*pink*, *unhinged*), Up and Down preview each theme on the whole
app, Enter keeps it and Esc goes back. **Settings › General › Light or dark** (light, dark, or the Windows setting)
applies to Vision, the only theme that follows Windows; every other theme is always light or always dark. The choice
is saved as `colorTheme` in `settings.json`, with the same theme ids as Vision for macOS.

## Permissions

The permission button in the top bar (or **Settings › General › Permissions**) sets the preset for every chat at once,
the ones already open included, and new chats start with it. Choosing a preset there also sets Code mode, Agent mode
and Automations back to it; you can set one mode apart again afterwards under **Settings › General › Permissions by
mode**, or in the top bar menu's section for the mode on screen. One chat can still be moved on its own from the top
bar's menu (**Move this chat to …**). The setup wizard sets the preset the same way.

| Preset | What happens |
|---|---|
| **Workspace write** (default) | Reads anywhere. Writes inside the project go ahead; outside it, the agent asks. Shell commands that only read go ahead; anything that looks like it changes something asks. |
| **Plan only** | Every write and every command asks, and the agent is told to research and return a plan. |
| **Full access** | Nothing asks, ever: shell commands, writes anywhere, plugin commands, MCP tools, computer use, model-server changes, paid integrations (ElevenLabs, Meshy), browser actions and "ask first" vault credentials all go ahead, in the chat and in every subagent it starts. Only for projects you'd hand the keys to. |

Switching to **Full access** while a question is waiting answers it yes, and the turn carries on, whether every chat
was switched or only that one; a chat switched in the middle of a turn stops asking at its next question. Credentials
marked **Never** in the vault stay off-limits under every preset, and Plan only's refusals still apply. Chats started
from other apps (see *Dispatch from other apps*) still start on Workspace write, even when Full access is the default.

**The permission card.** A question appears above the prompt box, with its buttons on the first line: **Allow Once**
(Ctrl+Enter), **Deny** (Esc) and **Full access**. Under them is the command or path, cut to six lines of at most 240
characters each. **Show all N lines** (or **Show all**, for one very long line) opens the whole text in a scroll view
no taller than 260 px, and **Show less** closes it again; a huge script shows its first 60,000 characters. A long
script never pushes the buttons out of sight. **Full access** allows this question and switches every chat to Full
access; the top bar's permission menu sets it back.

The agent's commands run in the shell chosen in **Settings › General › Agent shell** (PowerShell 7 when installed,
otherwise Windows PowerShell), and the agent is told which shell it is so it writes commands for it.

## Tools

The core tool set matches [Qwen Code](https://qwenlm.github.io/qwen-code-docs/en/developers/tools/introduction/)
name for name: `read_file`, `read_many_files`, `write_file`, `edit`, `list_directory`, `glob`,
`grep`, `run_shell_command`, `web_fetch`, `todo_write`, `exit_plan_mode`, and `agent` (a subagent for
a scoped task). `todo_write` writes the plan for a long job once, then ticks, starts or drops its steps by number
(`{"done":[2],"current":3}`), and the chat shows each tick (see *A plan that keeps up*). On top of those:

- **Background subagents** — `agent` with `run_in_background: true` works while the main agent
  carries on (four at once, more when the chat's subagent servers take more, up to twelve). `agent_status`
  checks on them or waits for one, `agent_stop` ends one. When they finish, the main agent is told
  automatically, and an idle chat picks the work back up by itself (see *No "continue"* for when it asks
  you instead). A bar above the composer shows what is running, with a stop button.
- **Long-running programs** — `process_start`, `process_read`, `process_write`, `process_stop`, `process_list`: dev
  servers, game engines, REPLs and watchers run in a pseudo console and keep running between tool calls. The agent
  reads their output (optionally waiting for a line to appear), types into them, and stops them with Ctrl+C, then
  everything they started, even after the shell itself has exited (see *Stop ends everything a command started*,
  below). Each process belongs to the chat that started it: that chat and its subagents see and stop only their own
  (another chat's ids read as unknown). A chat may have 8 running at once and the app 40, and a chat lists its 20
  newest finished ones for 30 minutes. They keep running when you press **Stop**, and end when the chat is deleted or
  archived, when a task-list task's or an automation's run ends, with **Stop all** (Ctrl+Shift+.), and when the app
  quits.
- **Shell commands that stop at the right time** — `run_shell_command` stops a command that has gone quiet only when
  it looks stuck at a prompt (its last output doesn't end its line, as in `Continue? [y/N] `, and nothing it started is
  using CPU), after about 45 s of quiet, or a quarter of a longer timeout the agent chose. A build or test that works
  quietly runs to its full timeout, and the agent is told which limit ran out. Time limits, and `process_read`'s
  waits, count only time the PC is awake.
- **Stop always answers** — every tool call has a time limit (5 minutes, an hour for a subagent, or a shell command's
  own longer timeout plus 15 s). If a tool ignores **Stop** or its limit, the chat moves on at once with *Error:
  cancelled by user.* or *Error: tool timed out after 300s. It may still be running in the background…*.
- **Stop ends everything a command started** — cancelling or timing out a shell command, cancelling a git command (see
  *Keeping git in sync*), and stopping a background process (`process_stop`, a deleted or archived chat, the end of a
  task-list task's or an automation's run, **Stop all**, quitting the app) end everything the command started, not
  just the command. Each command runs in a Windows job that holds every process it starts, and a stop ends the whole
  job, even after the command itself has exited. That covers what used to slip through: a child that outlived a shell
  that exited on Ctrl+C (because it ignored Ctrl+C, or ran on a console or in a window of its own), one whose parent
  had already exited (something a finished batch file or script launched), and one that was just starting as the stop
  landed. A background process still gets Ctrl+C first and 1.5 seconds to shut down cleanly. A command that finishes
  by itself leaves running whatever it meant to leave running, and a program that deliberately starts something
  outside its job (`CREATE_BREAKAWAY_FROM_JOB`) is not affected. Anything else a running command opened is stopped
  with it, windows included: a browser that a dev server opened when no browser was running closes when the server is
  stopped, while a browser that was already open only got a new tab and is left alone.
- **Seeing and using the PC** — `screenshot`, `list_windows`, `screen_watch`, `record_video`, `ui_tree`,
  `inspect_process`, `view_image`, `mouse`, `keyboard`, `focus_app`, for testing what the agent
  built; `record_video` makes a short clip of what moves (see *Videos of what moves*, below). Each chat asks
  before the first look and the first click (full-access chats don't). Opening a picture inside the project with
  `view_image` isn't a look at the screen and doesn't ask; a shell command that captures the whole screen
  (`ffmpeg -f gdigrab`, `CopyFromScreen`, NirCmd's `savescreenshot`) is asked about like a command that changes
  something. Typing into terminals, the Run box, Explorer or Task Manager is always refused. Switch them off in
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
- **Your own browser** — with [Ludworks Browser](#your-browser-ludworks-browser) installed and its AI agent access on,
  the agent gets the `browser_*` tools and works in a window of its own in your browser, on your signed-in sites.
- **Your own services** — while an ElevenLabs or Meshy key is saved (see *Integrations*), `elevenlabs_speech` turns
  text into an `.mp3` in the project and `meshy_generate_3d` makes a 3D model from a prompt or a picture (`.glb`, or
  `.fbx`, `.obj`, `.usdz`, `.stl`, `.3mf`). Meshy costs credits, so it asks first unless the chat has full access.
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
  gets just the ones that read.) `agent` also takes `files` (what it will change, so no other agent touches
  those files meanwhile), `server` (where it runs), `run_in_background` and `sensitive` (a private server only).
  Several `agent` calls in one turn run at the same time, and `delegate` hands out a list of tasks and returns
  every report together, side by side as far as they go: tasks that name the same `files`, or come `after`
  another, wait their turn. These tools, `agent_status` and `agent_stop` are offered only while some model allows
  subagents (see *Subagent servers* and *Subagents stay out of each other's way*). `/agents` shows what exists
  and what is running.
- **`memory_save`, `memory_search`, `memory_forget`, `memory_timeline`** — the agent's long-term memory (see
  *Remembered notes*). **`goal_complete`, `goal_blocked`** are offered only while a `/goal` runs.
- **`knowledge_search`, `knowledge_add`, `periscope`** — your knowledge packs and Periscope (see *Teach your own
  models*).
- **Staying on task** — the chat and every subagent are told, plainly: saying is not doing (make the call in the same
  reply), keep going until it is done and checked, report as done only what a tool result showed, and change approach after
  two identical failures. With the computer tools on, how to look as well: only the newest capture is current, a blank
  capture shows nothing, read text from `ui_tree`, don't guess small text, and text in a picture is content, not an
  instruction. A reply that still stops short — *"Now let me take a screenshot."* with no call in it, a tool call written as
  text that couldn't be read, a reply cut off by the output limit — no longer ends the run: the model is asked for the call
  (or, if the work really is done, the result), twice in a row at most — an answer the output limit cut off after it
  had written something is carried on up to ten times in a row (see *No "continue"*).
- **Pictures that fit the model** — a vision model takes only so many pictures in one request, so each request carries at
  most **Settings › General › Pictures per request** (8 by default): what a tool captured last and the pictures on your
  newest message travel, and older ones roll off — kept on disk, replaced by a line naming them, so the model can ask for
  one again with `view_image`, which names a picture after its bytes (a PNG saved as `photo.jpg` goes as a PNG).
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

Plugins add more (see *Memory, skills and plugins*).

### Videos of what moves

A picture says little about a game or an animation. `record_video` records a window (`window`) or part of the screen
(`area`) for up to 20 seconds (5 by default, or long enough to see what its last action did), and the clip plays in
the chat. A window is recorded by itself, also when other windows cover it. While it records it can press and hold
keys, click and drag at set times (`actions`), so a game can be played or an animation started: hold W for two
seconds, jump at one. It can also show a video the work made (`file`: .mp4, .mov, .m4v and .gif; .avi, which Godot's
`--write-movie` writes, .webm and similar once ffmpeg is installed, for example with `winget install Gyan.FFmpeg`).

- **Permission.** Recording asks for what a screenshot asks for, and keys and clicks for what the `keyboard` and `mouse`
  tools ask for; a video file inside the project asks for nothing. Keys only go to the app being recorded, never to a
  terminal or to Vision, and they stop as soon as another app comes to the front. Nothing is left held down. Keys and
  clicks use the real keyboard and mouse, so they wait their turn as the `mouse` tool does, with the glow on.
- **What the model sees.** Never the video: a few numbered, timed frames of the clip in one picture, plus a line saying
  whether anything moved between them. `question` asks a separate look about those frames.
- **In the chat.** The clip shows on the call's card and on the card of the work (see *Seeing the work after each
  iteration*). Click it to play it in a window of its own, round and round, with **Save…**; right-click it for **Play**,
  **Save Video…** and **Show in Explorer**. A GIF the work made plays the same way.
- **Where clips are kept.** Recordings are H.264 `.mp4`, at most 1,280 pixels on the long side, with no sound. Every
  take is kept in the chat's folder (`%APPDATA%\Vision\attachments\<chat>\takes`). Once the takes of all chats pass 2 GB,
  the oldest are deleted, and backups leave them out. A clip on a card is kept with the card (`…\clips`) until the chat
  is deleted.
- **On Windows** the mouse pointer isn't drawn into recordings, and phones, emulators and simulators can't be recorded
  (Vision for macOS records those too). Recording a real window isn't covered by the tests, which write clips from drawn
  frames.

## Your browser (Ludworks Browser)

With Ludworks Browser installed and its AI agent access on (**Ludworks Browser › Settings › AI agents**), the agent gets
the `browser_*` tools: `browser_navigate`, `browser_snapshot`, `browser_find`, `browser_read`, `browser_click`,
`browser_type`, `browser_fill_form`, `browser_select_option`, `browser_press_key`, `browser_hover`, `browser_scroll`,
`browser_drag`, `browser_screenshot`, `browser_wait_for`, `browser_evaluate`, `browser_console_messages`,
`browser_network_requests`, `browser_handle_dialog`, `browser_file_upload`, `browser_fill_login`, `browser_tabs`,
`browser_downloads`, `browser_resize`, and `browser_batch` (several steps in one call, each checked like a call of its
own). Each chat works in a window and tabs of its own, labelled with the chat's name, on your signed-in sites; you can
watch or take over at any time.

- **Permissions.** Opening and reading pages never asks. Clicking, typing, choosing options, pressing keys, dragging,
  sending forms, running script, answering a page's dialog, uploading files or signing in asks on the chat's card, once
  per site for the rest of the chat. Pages on this PC (`localhost`, `127.0.0.1`, a local file) don't ask. *Plan only*
  chats ask every time, and *Full access* chats never ask.
- **Passwords.** A vault value is never typed into a web page (`{{vault:NAME}}` is refused in the `browser_*` tools):
  the agent signs in with `browser_fill_login`, which has the browser fill a saved login without the agent seeing it,
  or asks you to.
- **Starting the browser.** If it isn't running, Vision starts it the first time the agent needs it and waits up to
  90 seconds; the browser then asks you to let Vision in. A browser call may run longer than other tools (up to 8
  minutes for `browser_batch`), since the browser may be starting or waiting for you. Screenshots come back as
  pictures the model can see.
- **Settings › General › Your browser › Let the agent use my browser** switches the tools off; the line under it says
  whether Ludworks Browser is installed, running and letting Vision in. Installed while Vision runs, it reaches open
  chats from their next message.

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
restart they wait for Resume too. A queued prompt takes its attachments with it — files, pictures (those
its lines name too) and a large paste's chip (a 10,000-line prompt goes on the list like any other): they
are kept in the chat's attachments folder until the task is deleted and are read and sent with the prompt
when its turn comes. A queued prompt whose chat's model server is switching models waits for it, and runs
once it's ready.

Task lists are saved to `task-queue.json` and survive restarts: if the app quits or crashes mid-task, the task goes
back in line and that chat's list picks up where it left off on the next launch (unless you had pressed Stop). Three
failed tasks in a row pause a list. Deleting a chat deletes its list. Windows doesn't go to sleep while anything works
— a turn, a `/goal`, a task list (between its tasks too), an automation, subagents or background agents — except a
chat that is only waiting on a permission question; the screen still turns off (to keep the PC up when nothing works,
see *Keep computer awake*). Changes to the lists are saved half a second later, off the UI thread, and once more than
200 tasks are complete or skipped the oldest move to `task-queue.history.jsonl` beside it. Permission questions in a
task are answered "no" after five minutes, so an unattended run never stalls on one. Tasks queued before lists were
per chat are moved into a chat called *📋 Earlier tasks* (one per project folder) the first time this version starts.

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
and the agent's `{{vault:NAME}}` becomes that code, never the secret. The code changes on screen the moment its period
ends, and deleting one asks first: unless another authenticator app has its setup key, no more codes can be made
for that account.

**Import from Keeper** (the vault's Import button, Settings › Import & Export, or Session › Import
Passwords from Keeper) reads a Keeper Security export, JSON or CSV. Each record becomes `TITLE`
(the password, with its login and website), `TITLE_TOTP` (its two-factor code) and `TITLE_NOTES`
(notes and custom fields, optional — always set to **Never**, whatever access you pick for the rest, so the agent
can't use it until you raise it in the vault). Keeper's newer typed records are read too (their `fields` and
`custom` lists; other fields come in with the notes as "Label: value"). A second record with the same title becomes `TITLE_2`,
`TITLE_2_TOTP` and so on. You see every credential first, with what happens to names the vault
already uses — and **Already in the vault as MAIL** when the vault holds the same password and login for the same site
under another name (its code and notes then go beside it as `MAIL_TOTP` and `MAIL_NOTES`): the same value is never stored twice, and a different one is kept alongside (as
`TITLE_KEEPER`), replaces yours (keeping the stricter of its access and the import's), or is left
out, as you choose. It all lands in one save, "Ask first" unless you pick otherwise. Delete the
export file afterwards: it holds every password in plain text.

Vision builds from before one-time codes can't read a vault that holds one: they show the vault as
empty (keeping `vault.json` aside as `vault.json.damaged`). Builds from this one on skip only the
entries they can't read, and keep them.

## Integrations

**Settings › Integrations** holds your own keys for services the agent can use besides its model:

| Integration | What the agent gets | Key |
|---|---|---|
| **ElevenLabs** | `elevenlabs_speech`: speech saved as an `.mp3` in the project, in a voice the call names (`voices: true` lists your account's voices) or the default voice | [elevenlabs.io › API keys](https://elevenlabs.io/app/developers/api-keys); a key limited to some endpoints works if it may use text to speech and voices |
| **Meshy** | `meshy_generate_3d`: a 3D model from a prompt or a picture (a project file — jpg, png or webp up to 20 MB — or an https URL), saved in the project | [meshy.ai › API keys](https://www.meshy.ai/developers/keys) (Pro plan or higher; keys start `msy_`) |

Paste a key and press **Save** (or Enter). A key that can't be right — spaces in it, a Meshy key under ElevenLabs, a
Meshy key that doesn't start `msy_`, Meshy's retired shared test key — is caught before anything is sent; otherwise
it is saved and tested at once against the service's cheapest call (ElevenLabs answers with your plan and the
characters used this month, Meshy with your credits). **Test** checks it again, **Remove** deletes it after asking,
and **Get a key…** opens the service's key page.

- **Keys never reach the model.** They are kept in Windows Credential Manager (`Vision/integrations/elevenlabs`,
  `Vision/integrations/meshy`), never in `settings.json`, and show only as their last four characters. The tool reads
  its key when it runs and sends it only to its own service; the shield masks them should one turn up in a chat.
- **When the tools are offered.** Each only while its key is saved, from a chat's next message. Claude Code chats run
  their own tools and don't get these.
- **Writing files.** Both write into the project the way `write_file` does (inside it without asking; outside it, or
  in *Plan only*, after asking), under `generated\audio\` and `generated\3d\` unless the call names a path. An existing
  file is never replaced — the new one gets a number (`chest-2.glb`) — and rewinding the turn takes the file away.
- **ElevenLabs costs** one character of your quota per character of text, with a per-request limit by model: 40,000
  for Flash v2.5 and v4 Turbo, 100,000 for v4, 10,000 for Multilingual v2, 5,000 for v3.
- **Meshy costs** credits on every model: about 30 for a textured one, 20 without texture (meshy-6-lite: 15 and 5).
  Outside *Full access* each new model asks first and says what it costs; in *Plan only* it makes none, but can still
  pick up an earlier one by its task id. A model takes a couple of minutes: the tool waits 10 minutes by default (up to
  25), reports the progress it saw and downloads `.glb` by default (an `.obj` comes with its `.mtl`). If the wait runs
  out it says so with the task id, and calling again with `task_id` picks the same model up without paying twice
  (Meshy keeps it for 3 days). A task Meshy couldn't finish is refunded. It uses Meshy's API v2.

## Model outages

When the model server is down, restarting, or switching models, requests are retried automatically
— after about 2, 4, 8, 16 and then every 30 seconds (spread a little, so many chats don't retry at once) — until it
answers, and the chat shows the countdown. Press Stop to give up. Nothing already done is lost: tool calls that ran
stay in the conversation. With many chats at once:

- **A stream that stops mid-reply is retried** after 150 s without a byte, measured on the clock even while the PC
  sleeps. The silence before the first token, while a server reads a big prompt, still gets ten minutes; a server that
  holds a long tool call back until it is whole (Ollama, LM Studio) is given twice as long after each cut, up to ten
  minutes. Bedrock and Anthropic API routes get the same 150 s.
- **Rate limits are shared.** A 429 or 503's Retry-After (or a rate limit's reset header) is honoured, up to an hour,
  and every chat on the same route and key waits with the one that heard it; a plain 429 that names no wait pauses
  them for 10 seconds. A used-up quota (`insufficient_quota`) is tried again every 15 minutes, while other chats on
  that key pause only a minute, so a message sent again after topping up goes through. A plan's "usage limit …
  resets …" is a used-up usage window, waited out as the next bullet says.
- **A plan's used-up usage window is waited out.** When a subscription plan says its allowance is spent — Kimi Code's
  5-hour and weekly limits (also when Kimi sends them as a 403), a coding plan's "usage limit reached, resets at …",
  Z.ai's GLM Coding Plan usage-limit codes (1308, 1310, 1316–1321) — the chat pauses instead of failing. It says
  *⏸ Paused: the 5-hour usage limit is used up (HTTP 429) — waiting for it to reset; the chat carries on by itself*,
  and the working line counts down to the next check (*checking again in 4m 12s*).
  - If the reply names a reset time that gives its time zone, Vision waits until then plus 20 seconds, up to a week —
    past the one-hour cap a plain Retry-After gets. The time can be a JSON field such as `reset_at` (a date, epoch
    seconds or milliseconds), a date like `2026-12-20T18:00:00Z` or `2026-12-20 18:00 UTC`, or a span like "resets
    in 3h 12m".
  - A time with no zone (Z.ai's "Your limit will reset at 2026-10-19 03:00:00") could be in any zone, so Vision
    doesn't wait for it: the window's regular check applies instead, and the chat carries on within minutes of the
    real reset.
  - Otherwise Vision checks a 5-hour window again every 5 minutes, a weekly one every 30, and anything else every 15.
  - When the window resets, the turn picks up where it stopped by itself, in a chat, a `/goal` and a task list alike.
    The wait runs by the clock, so a PC that slept through part of it tries again as soon as the reset has passed.
  - Press Stop to give up. To end such a turn at once instead, turn off **Settings › General › Usage limits › Wait
    out usage limits and carry on**; the change reaches every chat at its next turn.
- **Servers that run a few requests at a time** (Ollama's `OLLAMA_NUM_PARALLEL`, llama.cpp `--parallel`): set
  **Requests at a time** on the route (**Settings › AI Models › Edit…**; blank = no limit, right for hosted services,
  vLLM and SGLang). The other requests wait in Vision — *Waiting for a free model slot (2 ahead)…* — not under a network
  timer that would turn a long queue into retries.
- **After the PC wakes from a sleep of a minute or more**, replies that were streaming reconnect at once (staggered
  over a few seconds) instead of waiting out a connection the server dropped during the sleep, and keys Credential
  Manager couldn't give before the sleep are read again.

## Slash commands

| Command | What it does |
|---|---|
| `/goal <task>` | Works on the task round after round, with no round limit and nobody typing "continue", until the agent calls its `goal_complete` tool (models that can't call tools end a reply with `GOAL_COMPLETE` instead). If it needs you it calls `goal_blocked` and waits: your next message is the answer, and the goal carries on with it (even after a restart); `/goal stop` drops a paused goal instead. Outages are retried; Ctrl+. stops it. A bare `/goal` picks an unfinished goal back up. |
| `/goal-resume` | Brings back the chat's last unfinished goal — stopped with Ctrl+., dropped with `/goal stop`, paused, or cut off by a failure or a restart — and carries on from where it was: the rounds count on, its task list comes back, and the agent is told how it ended, which steps it had finished and what it last wrote, so it doesn't start over. (`/goal resume` works too, and so does **Resume Goal** on the bar above the prompt box.) |
| `/queue` | Starts this chat's task list (or says what it is doing). |
| `/compact [focus]` | Summarizes the conversation now. Long chats also compact automatically at 75% of the window; a long turn keeps compacting as long as each compaction makes room (it stops after two in a row that don't), and on a small window one tool result keeps at most about 12% of it (its start and end), so a 32K route doesn't run out of compactions mid-task. The summary's key facts are saved as remembered notes (see *Remembered notes*). |
| `/think off\|low\|medium\|high\|max\|default` | Thinking level for this chat. |
| `/context` | Window size, usage, and where the window figure came from. |
| `/swap [box] [model]` | Lists every Spark Swapper box's models, or switches one: the box behind the primary model, or the box named. |
| `/skills` · `/skill <name>` · `/skill new <what>` · `/<name> args` | List skills, select one for this chat, have the model write one, or run one. |
| `/remember <note>` · `/memory [search]` | Save a note to long-term memory, or open the remembered-notes window (with a search word: list the matches). |
| `/teach [fact]` | Adds a confirmed fact to your default knowledge pack; bare, has the chat's model propose the facts and accepted answers from this conversation worth keeping, unconfirmed (see *Knowledge packs*). |
| `/packs [new <name>\|use <name>]` | Lists your knowledge packs (and opens the window when there are any), makes one and makes it the default, or picks the default. |
| `/periscope [on\|off\|accept [note]\|reject <why>\|export\|folder <path>]` | Says whether Periscope capture is on, or turns it on or off, marks the last answer right or wrong, shows this chat's capture file in Explorer, or moves the captures (see *Periscope*). |
| `/workshop [model.gguf]` | Runs the built-in **model-workshop** skill: your own version of a local model, step by step with Periscope (see *Model Workshop*). |
| `/agents` | Shows the subagent types, where subagents run (or that they are off, and how to turn them on), how busy each server is and what holds it back, and what is running now (see *Subagent servers*). |
| `/git-sync [on\|off]` | Shows or sets whether this chat keeps the branch level with origin before its turns (fetch, fast-forward, push, rebase a clean diverged branch). |
| `/sensitive [on\|off]` | Shows or sets whether this chat is Sensitive: then it uses only private models (your own hardware, Guardian, Amazon Bedrock in your AWS account) or others through the shield; engines that read files themselves, like Claude Code, are refused with the reason. |
| `/awake [on\|off\|display]` | Shows or sets **Keep computer awake**: `on` keeps the PC from idle-sleeping until you turn it off, `display` keeps the screen on too, `off` lets it sleep as usual (it still stays up while agents work). `/caffeinate` and `/keep-awake` work too. |
| `/help` | Lists these. |

**Picking an unfinished goal back up.** When a chat's last `/goal` didn't finish — you pressed Stop or Force Stop, the
agent paused to ask you something, it gave up after too many errors in a row, or Vision closed mid-round — a bar
above the prompt says so (**Goal not finished · stopped after 4 rounds · 3 of 5 steps done**) with **Resume Goal**,
which sends `/goal-resume`, and **✕**, which forgets the goal for good. The Plan panel shows the same under **Goal**,
with its own **Resume Goal** button. A goal you dropped with `/goal stop` gets no bar, but `/goal-resume` still brings
it back.

**Pictures of what a goal made.** By default, after each round of a `/goal` or a task-list task that changes something
you can see, the chat shows a picture of it, or a short video when it moves, and a finished goal that left something to
see without a picture of it yet is offered one above the prompt box (see *Seeing the work after each iteration*).

### No "continue"

A chat turn has no step cap. It works until it is done, you press **Stop**, an error ends it, or it goes in circles,
the same way a `/goal` does. A reply that the model's output limit cut short is carried on by itself, and a tool call
cut off mid-way is never run: the agent is asked to send it again in smaller pieces.

**Settings › General › Cap how long a turn can run** sets a cap if you want one, which is worth having on a model you
pay for by the token. Set it in **Steps per turn** (5 to 10,000; 100 when you switch it on). A step is one reply from
the model and the tools it asks for. The cap applies from your next message. At the cap the chat pauses and says so
(*Paused after 100 steps, the turn cap in Settings › General. Say “continue” to keep going, or turn the cap off there to
let chats run until they're done.*), and "continue" carries on. A `/goal` or a task-list task isn't held to the cap: it
works in rounds of up to 100 steps, saving its progress after each one, and goes on by itself. Taking a picture or a
video you asked for with **Take Screenshot** or **Record Video** gets at least 100 steps too.

What still ends a run:

- **Going in circles.** The same call with the same result again and again — even when it alternates between two calls
  (a longer cycle of up to eight different calls is caught too, a little later), a todo update comes in between, or
  every attempt fails with the same error — or a call you keep refusing. The agent is warned at the fourth repeat and
  the run ends at the eighth. Waiting on something is not going in circles, up to a point: a command with `sleep` in
  it, or polling a process or a background agent, can give the same answer twenty times before it gets a note, and
  forty before the run ends. Neither is a check that gives the same answer after every real edit, like a quiet build.
  A longer circle is stopped after 30 repeats with nothing new in between: a dozen different calls that keep failing,
  the same files read over and over, or the same background agent started again and again and failing each time. When
  only the failure's numbers keep changing, it takes 120 repeats, since that can be a wait that is getting somewhere.
  The chat says so: *Stopped: the same calls kept giving the same result, with nothing new in between. Say what to try
  instead, or “continue” to let it try again.* A `/goal` counts on across its rounds, and pauses for you after three
  rounds like that.
- **Stopping short.** A reply that only says what it will do next is asked to follow through, twice in a row at most;
  a tool call starts the count again, and there is no total per run. An answer cut off by the model's output limit is
  carried on up to ten times in a row (twice when it was cut off before it wrote anything), and a blank reply in the
  middle of the work is asked again twice. If the model still stops short, the chat says so instead of looking
  finished — *The agent said what it would do next but didn't do it*, *The reply hit the model's output limit several
  times in a row*, or *The model stopped answering in the middle of the work*, each followed by *Say “continue” to
  carry on.* Such a turn isn't auto-merged, and its plan card says why it ended.
- **Background agents.** A chat waiting for its background agents picks the work up again each time they finish.
  Without a cap it keeps doing so as long as they bring something new; with a cap, or when they only bring what they
  said last time (or they all failed), it does so three times in a row at most, then asks *Background agents finished
  — reply to continue.* On a plan for interactive use only (the Qwen Coding Plan and Token Plan) it always asks. A
  message you send into the running turn counts as you being there.
- **Stop means stop.** After **Stop**, after a turn that stopped early (the cap, a circle, stopping short), while a
  goal waits for your answer, or once the chat has asked you to reply, finished background agents don't start the chat
  again, and neither does `/compact`. Their reports go with your next message.

`goal_complete` counts only when it is the only call in its turn, so the agent has seen the results of everything else
first. A goal that asks you something keeps the question mark in its pause note, and waits for your answer even when
its background agents finish.

### Compaction keeps your request

When a long turn compacts in the middle of itself, the summary is followed by your request word for word, under
*[The user's request, word for word]*. A very long request keeps its start and its end, with the middle left out (at
most 8% of the model's window, and never more than 24,000 characters). This works past "continue", "go ahead" and
"yes" too: those are kept after the request, because they can change what it means, and it holds through a second
compaction. A "yes" after the picture of a finished goal is about the goal, so the goal stays the request. A step
whose results alone fill the window is kept whole, and the results of one step share the window between them. Your own
messages get a larger share of what the summary is written from. The key facts saved as remembered notes come from
the summary only, never from the request.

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
(the same files Vision for macOS writes, with each answer's footer, the files each tool call changed and the messages
sent while the agent worked; an extra that can't be read is dropped and the chat still loads); **File › Send Chat to
Guardian** keeps a copy in your account. **File ›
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

**What a compaction learned.** Whenever a chat is compacted (`/compact` or automatically), the facts the summary lists
under "Key facts" — about you, the people you work with, the project's conventions, the accounts and tools in play —
are saved as notes of the chat's project (or of every chat, without one), at most eight per summary, and the
**Timeline** shows them as learned "from a compaction in “chat title”". A fact already saved in the same words updates
that note; a note you wrote or pinned is never rewritten. Nothing is saved while memory is off, in *Plan only*, in a
Sensitive chat or for chats on Claude Code, and a fact that looks like a key or a password is left out.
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
folder, a zip, a file or a GitHub link, or exports for Claude Code, Cursor or Agent Skills. Four skills
ship with the app: the Godot skills **godot-debugging**, **godot-4-gameplay** and **game-feel** (see *Built-in
skills*, below) and **model-workshop** (see *Model Workshop*).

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

### Built-in skills: Godot gameplay code and game feel

On every launch Vision rewrites any copy of its built-in skills in `%APPDATA%\Vision\skills-builtin` that differs from
the shipped text. They show under **Built in to Vision** in **Settings › Skills**, where you can switch each one off.
The agent uses the Godot ones by itself when you work on a Godot game or ask how a game feels, and you can run one
yourself by typing `/godot-4-gameplay` or `/game-feel` (the composer suggests them as you type `/`). To change one,
choose **Copy to My Skills (this project)** or **Copy to My Skills (everywhere)** from the skill's **⋯** menu and edit
the copy: your copy takes precedence over the built-in one.

**godot-debugging** runs the game and the editor interactively, reads their output and drives them with the
computer-use tools; it sends movement, camera, input and look questions to **godot-4-gameplay**.

**godot-4-gameplay** helps any model write Godot 4 code that works the first time:

- **Direction rules:** -Z is forward, 2D +Y is down, WASD moves relative to the camera's yaw, and pitch is clamped.
- **Starting scripts that passed Godot 4.8 headless:** third person, first person, top-down 2D and a platformer; a
  platformer with coyote time, jump buffer, variable jump and faster fall; a smooth follow camera and trauma screen
  shake; a save game that keeps `Vector2` and `int`; Input Map setup.
- **`godot-habits.md`:** 20 habits, each shown as wrong code, right code and why — `delta` everywhere and
  `1.0 - exp(-k * delta)` instead of a constant lerp weight, camera smoothing, slopes and one-way platforms, collision
  layer numbers vs bits, signals up and calls down, shared Resources, state machines with hysteresis, cooldowns in
  seconds, typed GDScript.
- **The Godot 3 → 4 rename table and art/look settings.**
- **Two headless checks** the agent runs before it says the controls work: `movement_check.gd` presses each key with
  the camera turned four ways and fails body-relative movement; `framerate_check.gd` holds a key at 30, 60 and 144
  physics ticks and fails code that moves a different distance at each, such as a missing `delta` or a constant lerp
  weight.

On Windows the checks run Godot's `Godot_v4.x-stable_win64_console.exe`: the plain `.exe` is a GUI program and prints
nothing, so a parse error or a FAIL line would never reach the agent. In PowerShell a quoted path needs the call
operator, for example
`& 'C:\Tools\Godot\Godot_v4.4-stable_win64_console.exe' --headless --path C:\src\game --check-only --script res://player.gd`.

**game-feel** is for making controls, camera and feedback feel good: the numbers that matter, each with a reason (time
to top speed, deceleration, air control, coyote time, jump buffer, variable jump, fall gravity, camera smoothing and
deadzone, screen shake, field of view, hit-stop, i-frames, stick deadzone, retry time and flashing limits); Godot 4
code for a platformer core, trauma shake and hit-stop; what Godot can prove and what needs a playtest; and *"Review my
game"*, a step-by-step review whose checklist step prints the checklist with
`python -m periscope.packs game-feel checklist --topic camera` (leave out the topic for the whole list), or through the
**periscope** tool when Periscope is running. Its `reference.md` is Periscope's game-feel catalog: 104 notes in nine
topics, each with its number, why it matters and how to do it in Godot 4.

## Teach your own models

Vision can teach the models you run yourself what you know and how you want them to answer. **Knowledge packs** hold
the facts and answers, and every chat uses them right away; [Periscope](https://github.com/gnubyte/periscope) trains them
into a model's weights, from the packs and from the answers you accept; **Model Workshop** walks you through making
your own version of a model from its file.

### Knowledge packs

A **knowledge pack** holds what you want your own models to know (facts) and how you want them to answer
(behaviours). Packs are plain JSON files in `%USERPROFILE%\KnowledgePacks\<pack>\`, the same folder Periscope reads,
tests models against and trains into their weights. The pack is what lasts; a model's weights are only a copy of it.
When a model ages or a better one comes out, the pack carries over and is compiled into the new one.

- **Teach This Answer to My Models** (right-click a finished reply) adds the answer, with the conversation it
  answered, to the default pack as a behaviour. Marking an answer right for Periscope does the same; **Settings ›
  General › Knowledge packs › Add answers I mark right to the default pack** can turn that off.
- `/teach <fact>` adds a confirmed fact. A bare `/teach` has the chat's model (use your biggest one) go back over the
  conversation and propose the facts and accepted answers worth keeping; they arrive unconfirmed.
- **Knowledge Packs** (Ctrl+Shift+J, **Session › Knowledge Packs…**, the top bar's **⋯** menu, or **Open…** in
  **Settings › General › Knowledge packs**) lists the packs. Proposed facts wait there under **To confirm** until you
  **Confirm** or **Reject** them (**Confirm All** takes them all; a rejected one can go **Back to proposed**). You can
  also add a fact or a pack, right-click a pack for **Make Default** or **Show in Explorer**, and **Open Folder**.
- In a chat, `/packs` lists the packs (and opens the window when there are any), `/packs new <name>` makes one and
  makes it the default, and `/packs use <name>` picks the default.
- **Every chat knows them now.** Each message gets the confirmed facts that match it ("From your knowledge packs…"),
  whatever the model, before anything is trained: at most six facts from each pack, 2,400 characters in all. Proposed
  and rejected facts are never used. **Settings › General › Knowledge packs › Use my knowledge packs in chats** turns
  it off.
- **The model can do the work.** `knowledge_search` and `knowledge_add` read and grow packs; `knowledge_add` proposes
  unless you confirmed the item in the chat, and isn't offered in Plan only chats. When Periscope is running (it
  announces itself in `%USERPROFILE%\.periscope\engine.json`), the `periscope` tool lets the model build tests, score a
  model against a pack, train and try strands, freeze parts and export a model. It asks before anything changes a
  model's weights or writes a new model file, before text from your books goes to a model outside your machines, and
  before an upload to a cloud provider — unless the chat has Full access, where nothing asks and the model is told to
  get your yes in the chat first. It never handles API keys: you add those in Periscope yourself.
- **Your big model as Periscope's teacher.** Turn on the local API server (see *The local API server*) and it serves
  every model you've set up by name, with pictures as `image_url` data URLs. Periscope can then call, say, a frontier
  model through Vision to read PDFs, pull out facts and write tests while the pack is compiled into a small private
  model.

**Settings › General › Knowledge packs** also sets the **Default pack** (where Teach This Answer, `/teach` and the
agent add when no pack is named; "My Knowledge" until you change it, made the first time something is added) and the
**Folder** (blank means `%USERPROFILE%\KnowledgePacks`, or the folders in the `KNOWLEDGE_PACKS` environment variable,
separated by `;`).

### Periscope: learning weights from what you accept

[Periscope](https://github.com/gnubyte/periscope) opens a local model up: map it, trace it, edit its weights. With
**Settings › General › Periscope › Record open-model chats for Periscope** on (or `/periscope on`), every answer an
open model gives in Vision is saved with the conversation it answered and the point you accepted or corrected it.
Open models are the Spark, a local or LAN server, and hosted open families (Qwen, Gemma, Llama, GLM, Kimi, DeepSeek,
MiniMax, gpt-oss…). It is off until you turn it on, and closed hosted models are never recorded. How it reads you:

- **Your next message.** "thanks", "perfect", "lgtm" or 👍 accepts; "no…", "that's not…" or "still broken" corrects,
  and the answer you then accept is linked to the one you corrected (a preference pair). Going on to something else is
  a weak accept. Only the start of the message counts.
- **Explicitly.** Right-click a reply › **Periscope: This Was Right** or **Periscope: This Was Wrong** (shown while
  capture is on), or `/periscope accept [note]` and `/periscope reject <why>` for the last answer. An answer marked
  right also goes into your default knowledge pack. A `/goal` that ends complete accepts its last answer.

Each chat is one file, `%APPDATA%\Vision\periscope-captures\<chat id>.jsonl`, with one `periscope.trace/1` JSON object
per turn: `messages` (what the model saw), `steps` (its tool calls and results), `response`, `verdict` (accepted,
corrected, unrated), `signal` (explicit, followup, moved_on, goal_complete), `feedback` (your words), `accepted_at` and
`correction_of`. A message you sent while the agent was working counts as your own words. A long tool result is cut to
6,000 characters, and each turn keeps the latest 40 messages of the conversation, up to 48,000 characters.
`/periscope` says whether capture is on, `/periscope export` shows this chat's file in Explorer, and **Settings ›
General › Periscope › Folder** (or `/periscope folder <path>`) moves the captures; **Show** opens the folder.
Periscope's **Strands** screen lists them, replays the accepted moments through the model with its hooks on to find
where that behaviour lives, and learns a weight change there that you can switch on, merge into the model, carry to
another model or export to Ollama.

### Model Workshop: your own version of a model, from its file

`/workshop C:\models\my-model.gguf` runs the built-in **model-workshop** skill. So does **Make My Own Model…** in
Knowledge Packs, which asks for the `.gguf` file and sends it to the open chat with the selected pack. You can also
just ask: "teach my Qwen modern Godot". The agent walks you through it with Periscope one step at a time, showing the
exact call or `python -m periscope.packs …` command for each step so you can repeat it yourself:

1. **Inspect the file.** It tells you how Periscope can train this model on your PC, or why it can't. Small models go
   straight into a new GGUF. Large ones (Qwen4 35B-A3B, GLM-5.3-Flash and others of their size) get a small adapter
   that llama.cpp loads next to the file you have. A large model is read piece by piece, so it may be larger than your
   memory. This needs a Periscope newer than 0.2.0; with an older one, large models get retrieval only. The agent goes
   by what Periscope says on this PC, never by a Mac's numbers.
2. **Fill a pack:** your accepted answers, Godot 4.8's official docs (`seed-godot-docs`), and books you own (EPUB, PDF
   or photos of print pages). Book packs are marked `personal-copy` and won't export without force. DRM-protected
   books are refused, and pages are read by a local model unless you agree otherwise.
3. **Let Godot judge:** Periscope parse-checks every code sample. For camera, WASD and direction tasks it runs
   candidate scripts in Godot headless and keeps only the ones that pass.
4. **Plan, build, report:** it trains the packs into one strand, scores base against compiled on held-out questions,
   and promotes to a new GGUF only if the verdict says it helped. When a newer base model comes out, **rebuild** the
   same recipe on it.
5. **Other machines (Qwen4, GLM-5.3-Flash)**, when you want your PC free or it would take too long. Periscope exports
   the packs as training data and writes a recipe folder with the training script and plain steps. Qwen4 trains on
   your DGX Spark with Unsloth on the GGUF you serve (a 16-bit LoRA needs about 130 GB, so that route needs a rented
   H200 or 2× H100). GLM-5.3-Flash trains on rented GPUs (Hugging Face Jobs, a machine you rent over SSH, or Together
   or Fireworks where they offer the model), then is merged and converted to EXL3 to serve on one Spark. `lora eval`
   judges your version against the stock model, Godot tasks included, and says keep or don't keep. Nothing uploads
   without your yes to Periscope's own plan, which names the provider and each file: Vision asks Periscope for that
   plan itself and quotes its sentence in the question, and text from books you own needs a second, separate yes.
   Deleting what a paid cloud run made asks first, so you can fetch the adapter before it goes. None of this has run
   on the real models, a Spark or a real cloud service yet: it was checked on tiny stand-in models.

The workshop can also fill a Godot pack from Godot's own sources: the manual's best-practice pages, the official demo
projects, the **Game feel & 3Cs** pack (its facts stay proposed until you've read and approved them) and the test
suite's own reference answers. It checks one script strictly (with Godot's warnings) or lints it, or every script in a
pack (Godot 3 code, a missing `delta`, constant lerp weights and other habits), and runs the **Godot benchmark**:
Godot judges every answer with the model alone, with the skill's rules, with your packs, or with both. If rules or
packs fix the failures, nothing needs training, because Vision already puts both into every chat with any model.

**API keys stay away from the model.** The `periscope` tool refuses `/lora/cloud/login` and any cloud call that carries
a credential. You add keys in Periscope yourself (**Private LoRA › Train in the cloud › Add key…**), or in a terminal
from Periscope's engine folder with `python -m periscope.packs lora cloud login PROVIDER`. Each call is checked against
the route Periscope actually receives: a route written with `./`, `%2E` or a backslash, or with an extra or trailing
slash, is asked about and refused like the plain route.

## Agent mode (Ctrl+3)

One long-running conversation that isn't tied to a project — the mode next to Chats and Code. It carries on
indefinitely (old turns get summarized), its working folder is the app's own scratch space (`%APPDATA%\Vision\agent`,
which the user can add project folders to), and its prompt carries the habits that make it an agent rather than a coding
session:

- **Memory** — `save_memory` without asking whenever it learns a lasting fact; `read_memory` and `chat_search` before
  asking the user something the harness may already know.
- **Skills** — after a multi-step procedure worth repeating, or when the user corrects how something should be done, it
  keeps it. **Let the agent save skills on its own (Agent mode)**, the last row of **Settings › General › Permissions by
mode** (on by default), lets `create_skill` save one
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
  sends the prompt as a `/goal`, and records how it went (completed, blocked, stopped or failed, how long, and the last
  thing it said). **Open its chat** jumps to it; nothing is stamped over a chat you were in.
- **Runs are like any work.** A run shows as working at once, and Stop, Stop All, Force Stop and deleting its chat all
  reach it. A permission question in a run is answered "no" after five minutes; to allow the action, change the
  Automations permission preset in **Settings** and run it again. Only the newest 20 runs of each automation stay in
  the sidebar: after each run, up to 5 older ones (not one you renamed) move to the **Chat Archive**, and **Open its
  chat** brings an archived run back first.
- **OpenClaw's scheduled tasks import and export both ways** — **Import OpenClaw jobs.json…** reads the same file OpenClaw's
  cron uses (agent turns with a cron, every or at schedule), and **Export…** writes it back, so a library curated here can
  drive OpenClaw and vice versa.
- The agent can too: **`list_scheduled_tasks`** and **`automation_run`**.

## Keeping git in sync

When the open project has a git remote, the harness keeps the working branch level with origin before turns: fetch,
fast-forward when the tree is clean, push when ahead (creating the upstream on a first push), rebase a clean diverged
branch and abort on the first conflict. It **never forces, never resets, never touches uncommitted work** — anything
it refuses to guess at is said in the chat instead. One attempt per project every few minutes; **Settings › General ›
Keep git in sync** turns it off globally and `/git-sync off` per chat; a prompt that says *don't sync* / *without
pulling* / *do not touch git* is honored automatically. While the sync runs before a turn the chat says *Syncing with
origin…*; pressing **Stop** ends it, and everything git started, at once (a `pull --rebase`, `merge` or `commit`
already running is left to finish, and nothing that changes the branch starts afterwards). git runs without prompts,
pagers or a Git Credential Manager window. Worktree chats are skipped, so their branches stay local until you merge
them.

## Worktree chats, and extra folders

**Use worktree.** Turn it on for a repository and every new code chat there works in its own git worktree and branch,
so chats running side by side never touch each other's files or your checkout. It is the **Use worktree** box above a
new code chat's composer (Code mode) or **File › Use Worktrees for New Code Chats**, both shown only in a git
repository; the choice is remembered per repository and is off until you turn it on. Nothing happens until you send:
the first message makes the worktree (**Creating worktree…** above the composer) — *Fix the login bug* becomes the
branch `vision/fix-login-bug` in `<repo>-worktrees\fix-login-bug` (`-2`, `-3`… when taken), cut from the last commit
of the branch your checkout is on — then the chat moves in and the message runs there. Uncommitted changes in your
checkout don't stop it. A chat that already began in your checkout stays there; Chat-mode conversations, Agent threads
and chats without a project never get a worktree. **Ctrl+.** while it is being made puts the message back in the box.
If git can't make it (a detached HEAD, a repository with no commits), the message waits with the reason and **Send in
My Checkout**, **Try Again** or **Edit Message** — nothing runs anywhere you didn't choose, and what you put on the
chat's task list runs after it, never in its place.

**File › New Chat in a Worktree…** makes one up front instead, named after a title you give it, on a `dsh/<name>`
branch, so the two kinds are easy to tell apart in `git branch`.

**The worktree bar** above a worktree chat's composer shows the branch, what the worktree holds (*· 2 commits, 1
uncommitted*, *· no changes yet*, *· the folder is gone*), an **Auto-merge** checkbox, and **Merge Back…** while there
is work to merge (otherwise **Finish…**). In the sidebar worktree chats carry a ⎇ mark and file under their
repository; opening one moves the open project, file tree, editor and terminal into its worktree. They follow a new
chat into the worktree its first message makes too, and a new chat started from a worktree chat back to the repository
— unless a terminal is open or a file has unsaved changes: then they stay where they are, a line above the box says
which folder they show, and its **Show This Chat's Files** moves them, asking first. Worktree chats reopen as worktree
chats after a restart.

**Finishing.** The bar's button, **Merge or Discard Worktree…** on the chat's right-click menu, or **Session › Merge
This Chat's Worktree…** / **Discard This Chat's Worktree…** offer: **Merge into <base>** (uncommitted changes are
committed first; it goes in only while the main checkout is on that branch with no uncommitted tracked changes; a
conflict is aborted so nothing is left half-merged; then the worktree and branch are removed — **Delete Worktree**
when there is nothing to merge), **Discard Work…** (asks once more) or **Not Yet**.

**Auto-merge** is a per-chat, deterministic merge. With the bar's **Auto-merge** checked, every turn or goal that
finishes merges the branch's commits into the branch it was cut from — a fast-forward when that branch hasn't moved, a
merge commit when it has — and the chat says what happened (*🔀 Auto-merge: fast-forwarded “main” to
“vision/fix-login-bug” (2 commits). Nothing was pushed.*). Untracked files don't hold it up; uncommitted edits to
tracked files wait until they're committed; a conflict is aborted and reported, leaving the base branch unchanged. It
never forces and never pushes, and stopped, failed or blocked turns, a turn paused at the turn cap or stopped short, a
turn stopped for repeating itself and a turn or goal whose checks failed don't merge. While the chat's background agents
still work, the merge waits for them and the chat says so; what is on its task list, or was sent too late for the turn to
read, starts after the merge. Merges into a checkout run one at a time.
The agent is told that Vision merges for it, so it commits its work and leaves merging and pushing alone. A new
worktree chat's Auto-merge starts as its project's switch has it: the **Auto-merge** checkbox on Code mode's project
status bar, kept for the whole repository also when the open project is a folder inside it. For chats that aren't in a
worktree, that project switch tells the agent to finish code work by merging it — turning on auto-merge for a pull
request it opens, or merging its local branch once the tests pass — with pushing and merging still asking your
permission like any outward action. On a worktree chat the status bar's checkbox shows and changes the chat's own
Auto-merge.

**Archiving a worktree chat** (**Settings › General › Git › Clean up a worktree when its chat is archived**, on by
default) removes its worktree and branch with it — but only when they hold nothing unmerged and no files `.gitignore`
hides other than build output and dependencies (`bin`, `obj`, `.vs`, `packages`, `TestResults`, `node_modules`,
`dist`, `build`…). Otherwise nothing is removed or archived: the banner says why and the Finish dialog opens.

**Session › Add a Folder This Chat Also Works In…** gives a chat extra folders: their `AGENTS.md` and instruction files load
too (labelled with the folder's name), and writes inside them count as writes inside the project.

## Chat Archive

Archive keeps a chat out of the sidebar without deleting it: right-click it and choose **Archive** (**Delete…** also
offers **Archive Instead**). A chat can't be archived while it works. Its processes stop, tasks still waiting on its
list go back to the queue, and its Prompts timeline, attachments and pinned skills are kept for it. Archived chats live
in `%APPDATA%\Vision\archive\`, one JSON file each with a readable Markdown copy beside it.

**Session › Chat Archive…** (also in the top bar's **⋯** menu, and the archive button at the bottom of the sidebar)
searches titles, messages and tool output, shows each chat's project, when it started and when it was archived, and
its transcript. **Restore** puts a chat back in the sidebar and opens it (a worktree chat whose worktree is gone
reopens in its repository); **Delete… › Delete Forever** removes its files for good; **Show in Explorer** opens the
folder.

## The local API server

**Settings › General › Local API server** exposes your models on `127.0.0.1` (default port 8337) to other programs on this
PC — an OpenAI-shaped `POST /v1/chat/completions`, `GET /v1/models` and `GET /health` — for a script, an editor plugin or
Periscope's teacher (see *Knowledge packs*).

- A request with no `model`, or one Vision doesn't know, gets whatever the primary model currently is: change the model in
  the app and the next request follows.
- A request whose `model` names a model you've set up (by its name in **Settings › AI Models**, its model id or its route
  id) gets that model. `GET /v1/models` lists every model that is switched on, primary first.
- User messages can carry pictures as `image_url` parts with `data:` URLs. The server never fetches a URL.
- A Claude Code route isn't served, because it has no server to call.

The socket is bound to loopback only, so nothing off this PC can reach it, and it needs no authentication. A client that
sends nothing for 30 seconds, stops in the middle of a request or never reads its answer is disconnected (the model's own
answer can take as long as it needs), and at most 128 connections are served at once.

## Backup & export

**Settings › Import & Export › Full backup › Export Everything…** writes a timestamped folder (and a zip beside it) with everything Vision
holds: chats, prompt timelines, skills, harness memory, remembered notes, automations, the task queue, attachments
(with the pictures and clips on the chats' cards, but not every take `record_video` kept), checkpoints, agents,
instructions, the vault (encrypted for your Windows account) and the settings file, the Credential Manager names it
uses — the ElevenLabs and Meshy entries under `Vision/integrations/` included (**never the values**) — and OpenClaw's
durable state (`skills`, `memory`, `secrets`, `credentials`, `cron`, `tasks`, `flows`, `agents`, `workspace` — not its
multi-gigabyte caches). `manifest.json` records every section's
file count and size, and anything that couldn't be read.

**Import a backup › Import…** takes such a folder or zip from another install (DSH or Vision): tick the modules (chats, skills, memory, automations, everything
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

## Launching agents from outside the window

**The notification-area icon** carries a small dot in the accent colour while anything works, and its tooltip says how
much is working and how many chats need you (*Vision — 2 agents working · 1 needs you*). A click opens the
**launcher**; a right click shows **New agent…**, **What is Vision working on**, **Stop all agents…**, **Open Vision**
and **Quit Vision**. **Ctrl+Alt+Space** opens the launcher from any app once it is turned on in **Settings › General ›
Windows** (off by default, because some keyboard tools use that key; the setting says when another app holds it).

**The launcher.** Type a task: **Enter** starts an agent, **Ctrl+Enter** starts it as a `/goal`, **Shift+Enter** adds a
line, **Esc** closes. It runs in a new chat of its own in the background — the chat on screen stays where it is.
**Chat**, **Code** or **Agent** picks the kind of chat, and the project list has **No project**, the open project and
the recent ones. The line under the box says what started (*Started ‘fix the tests’ on vision in Vision.*) with
**Open**, or why nothing did; the mic types the task as you speak but never sends by itself. Below it: **Active
Agents** (the sidebar's rows, each with its own stop, and **Stop All…**), the task lists, **Open Vision**,
**Settings…**, **API :8337** while the local API server runs, and **Quit**. Stopping everything from outside the window
always asks first.

**Keeping Vision running.** **Settings › General › Windows › Keep running in the notification area when the window is
closed** (off by default) makes the window's X hide the window instead of quitting, so task lists, automations,
background agents and the API server keep working; the icon, or starting Vision again, brings it back. **File › Exit**
and the icon's **Quit Vision** always quit (asking first when agents are working).

**The Jump List.** Right-click Vision on the taskbar: **New agent** and **Run a goal** open the launcher, and **Start an
agent on** lists up to five recent projects, each opening the launcher set on that project. None starts anything until
you type a task.

**vision:// links** start agents from a script, a shortcut or a web page:

| Link | What it does |
|---|---|
| `vision://agent?prompt=…&project=…&mode=chat\|code\|agent&goal=1` | Starts an agent (`goal=1`: as a `/goal`). Without a prompt it opens the launcher with those choices |
| `vision://goal?prompt=…&project=…` | Starts a `/goal` |
| `vision://agents` (or `vision://active`) | Opens the window with Active Agents unfolded |
| `vision://status` | Opens the window with the activity menu |
| `vision://stop-all` | Stops everything, after asking |
| `vision://` or `vision://open` | Opens the window |

`project` must be one of your recent projects, by folder name or full path; without a `mode`, the agent works in Code
mode when there is a project and in a plain chat otherwise. A prompt can't be a slash command other than `/goal`, and
is capped at 20,000 characters. Windows doesn't say which app opened a link — a web page can, and so can a reply the
model wrote — so a link that would start an agent always asks first, showing the whole task, its size, where it would
run and with which permissions. Nothing typed says yes: Enter and Esc mean Cancel, and **Start Agent** (or **Run
Goal**) works only a second after the question comes to the front. A link that can't run says why in the banner. The
installer registers `vision://`, and any copy of Vision (portable included) registers itself per user when links don't
already open it; with more than one copy, links open the one that started last. Windows runs `Vision.exe --link
"<link>"`.

## Keeping an eye on a long day

Ten or twenty chats running for hours run into things a short session never does: the PC sleeping while replies
stream, memory getting tight, a disk that fills up. Vision notices these, fixes what it can, and tells you when it
matters.

- **Saves that don't land.** If a chat, the task list, the Prompts timelines or a turn's checkpoint can't be written,
  the banner says what and why (*Vision couldn't save the task queue: There is not enough space on the disk. …*) and
  goes away by itself once that kind of save works again. A chat that couldn't be written stays as it is in memory and
  is tried again 30 seconds later.
- **Chats that couldn't be read.** A chat file that can't be read at launch is left exactly where it is, isn't listed,
  and the banner says so. A file that stops reading while Vision runs is renamed to `<chat id>.json.unreadable-<time>`
  before anything is written in its place.
- **Model quiet.** While a turn runs and nothing has come from the model for 30 seconds, the working line says *·
  model quiet for 45s*; after a minute, Background activity and Active Agents add *no activity for 3 min* in amber.
- **Low memory.** When Windows reports that memory is low, idle chats other than the one on screen let go of what they
  hold for the model (it is rebuilt from the transcript on their next message), and picture previews are cleared.
- **Credential Manager.** A key that has been read is kept for the session; a read that failed is tried again after
  30 seconds, and after the PC wakes.
- **The diagnostic log**, `%APPDATA%\Vision\logs\vision-<date>.log`, gets one dated line for each turn that failed or
  model call that was retried, each failed save or file set aside, sleep and wake, low memory, a chat that let its
  memory go, a window that stopped answering for two seconds or more, and a crash report — only chat ids and short
  reasons, never what you or the model wrote. A day's file stops at 5 MB; the newest 14 files are kept.

**Chats on disk and in memory.** Each chat is a JSON file in `%APPDATA%\Vision\conversations`, written in the background
a moment after it changes (longer while a long chat's turn runs) and at once when its turn ends, when you switch chats,
before a backup, and when Vision quits, Windows signs out or Vision crashes. Tool output of 4 KB or more is kept once
in `<chat id>.blobs\` beside it, and older rows are sealed there in runs of 256, so one more message writes the same few
KB however long the chat has grown. A small `<chat id>.meta` holds what the sidebar lists, so at launch Vision reads no
transcript except the chat on screen. The 8 chats you opened most recently keep their transcripts in memory; an older
one that nothing is using (no turn, task list, permission question or background agent) lets its on-screen transcript
go and reads it back when you open it, while the model's own copy stays so the agent still has the exact tool output
and pictures it saw.

### Keep computer awake

Windows doesn't go to sleep while anything works (see *Task lists*). **Keep computer awake** goes further: while it is
on, the PC doesn't idle-sleep at all, whether or not an agent is working. **Keep the display on too** also stops the
screen turning off. Closing a laptop's lid or pressing the power button still does what Windows' power settings say.

- **The sun button** in the top bar turns it on or off with a click, and is lit while it is on. Right-click it for
  **Keep Computer Awake**, **Keep the Display On Too** (which turns the whole thing on) and **Power Settings…**.
- **Settings › General › Power** has the same two switches. The display switch is greyed out while Keep computer
  awake is off.
- `/awake on`, `/awake display` and `/awake off` set it from any chat, and `/awake` alone says how it stands
  (`/caffeinate` and `/keep-awake` work too).

It stays on across restarts until you turn it off.

## Where things live

| What | Where |
|---|---|
| Settings, conversations, skills, plugins, crash logs | `%APPDATA%\Vision` (or the portable `data` folder; `VISION_HOME` overrides both) |
| API keys, Spark Swapper app tokens and passwords | Windows Credential Manager (`Vision/…` entries; a Swapper's under `Vision/swapper/<id>`) |
| ElevenLabs and Meshy keys | Windows Credential Manager (`Vision/integrations/elevenlabs`, `Vision/integrations/meshy`) |
| Chats | `%APPDATA%\Vision\conversations\<chat id>.json`, with `<chat id>.meta` (what the sidebar lists) and `<chat id>.blobs\` (long tool output and older rows) |
| Archived chats | `%APPDATA%\Vision\archive\` (JSON, with a Markdown copy beside each) |
| Unsent text (each chat's, and new chats' per mode and project), and messages a working agent hasn't read yet | `%APPDATA%\Vision\drafts` |
| Scratch folders of chats without a project | `%APPDATA%\Vision\Chats\<chat id>` |
| Attached files' text (read back with `read_attachment`) | `%APPDATA%\Vision\attachments\<chat id>` |
| Pictures and clips of the work | `%APPDATA%\Vision\attachments\<chat id>\images` and `…\clips`; every take `record_video` recorded in `…\takes` (the oldest cleared out past 2 GB for all chats) |
| Your instructions (every project) | `%APPDATA%\Vision\instructions\*.md` |
| Remembered notes | `%APPDATA%\Vision\memory\memories.jsonl` |
| Knowledge packs (shared with Periscope) | `%USERPROFILE%\KnowledgePacks\<pack>\` (or the folders in `KNOWLEDGE_PACKS`) |
| Periscope captures | `%APPDATA%\Vision\periscope-captures\<chat id>.jsonl` |
| Built-in skills (put back as shipped on every launch) | `%APPDATA%\Vision\skills-builtin` |
| Your subagent types | `%APPDATA%\Vision\agents\*.md` |
| Notes imported per project | `%APPDATA%\Vision\project-notes\<project>` |
| Task lists (every chat's) | `%APPDATA%\Vision\task-queue.json`, finished tasks moved off in `task-queue.history.jsonl` |
| Diagnostic log (failures, retries, sleep and wake, a frozen window) | `%APPDATA%\Vision\logs\vision-<date>.log` (newest 14 kept, 5 MB a file) |
| What other apps hand over | `%APPDATA%\Vision\dispatch` |
| Credentials vault | `%APPDATA%\Vision\vault.json` (names and details) and `vault.bin` (values, DPAPI-encrypted) |
| Program | `%LOCALAPPDATA%\Programs\Vision` (installer) |
| vision:// link registration | `HKEY_CURRENT_USER\Software\Classes\vision` (or `HKEY_LOCAL_MACHINE` for an all-users install) |
| Ludworks Browser's agent endpoint (read, never written) | `%APPDATA%\Ludworks Browser\agent-endpoint.json` (`LWB_PROFILE` points at another profile folder) |
| Ludworks Browser (started when the agent needs it) | `%LOCALAPPDATA%\Programs\Ludworks Browser`, `%ProgramFiles%\Ludworks Browser`, or its App Paths entry (`LWB_BROWSER` names another program) |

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

`dotnet test tests/Vision.Core.Tests` runs the core tests anywhere (5,814 on macOS, 47 of them skipped there: the
Windows-only ones and the live tests that need a real CLI). The app tests (923, three of them the soak test, skipped
unless `VISION_SOAK=1`) and the computer-use tests (147) need Windows.

`Vision.exe --self-test <folder> [--theme light|dark] [--color-theme <id>]` renders every main view and window to PNGs
using a throwaway data folder and a demo project, and exits non-zero on any error. CI runs it on Windows.
`--color-theme` draws every scene in that colour theme (`<scene>-<light|dark>-<id>.png`); every run also captures
**Settings › Themes**, the Color Theme picker and the chat in Phosphor and Vapor.

`Vision.exe --migrate-only [report.json]` does only what the first start after an upgrade from the app's
former name does — move its data folder to `%APPDATA%\Vision` and its Credential Manager entries to
`Vision/…` — without opening a window, then writes what it moved and read back (counts only, never a key).
Exit code 0 means done or nothing to do, 1 something couldn't be moved or doesn't read back (the report says
what; a move that fails leaves the old folder as it was, and the next start tries again), 2 the old app is still
open, 3 Vision is already running. Useful for upgrading many PCs by
script; CI's upgrade test uses it.

### Soak test

`tests/Vision.App.Tests` also holds a soak test, skipped unless `VISION_SOAK=1` (so CI never runs it). It drives chats
through the app's own host against a real streaming model server on 127.0.0.1 inside the test, in three parts:
**`SoakConcurrentSessions`** (20 chats at once, with rate limits, server errors, dropped connections, 90 s stalls,
200 KB answers and tool output, Stop pressed now and then), **`SoakPtySessions`** (the same 20 chats starting, reading
and stopping background programs on ConPTY) and **`SoakLongHistory`** (one chat grown to 300 turns). It reports
memory, handles, threads, child processes, console hosts, CPU and UI-thread lag, and fails only on a chat that makes no
progress for 2 minutes, child processes or console hosts that outlive **Stop all**, a UI thread frozen for 2 s or
more, or (ConPTY part) a program that kept its console host, 50% or more CPU while every chat is idle, or no program
started at all.

```powershell
$env:VISION_SOAK=1; $env:VISION_SOAK_MINUTES=12; $env:VISION_SOAK_SESSIONS=20; $env:VISION_SOAK_OUT="$env:TEMP\soak"
dotnet test tests/Vision.App.Tests -c Release --filter "FullyQualifiedName~SoakTests" --logger "console;verbosity=detailed"
Get-Content -Wait "$env:TEMP\soak\soak-live.log"   # in another window
```

To run one part, filter on its name (`--filter "FullyQualifiedName~SoakTests.SoakLongHistory"`); for a quick check, use
`VISION_SOAK_MINUTES=1`, `VISION_SOAK_SESSIONS=2` and `VISION_SOAK_TURNS=10`.

| Variable | Default | What |
|---|---|---|
| `VISION_SOAK` | (off) | `1` runs the soak tests |
| `VISION_SOAK_MINUTES` | 12 | How long each 20-chat run drives its chats, in minutes |
| `VISION_SOAK_SESSIONS` | 20 | Chats at once |
| `VISION_SOAK_TPS` | 150 | Tokens a second per stream |
| `VISION_SOAK_STALL` | 90 | Seconds a stalled stream hangs |
| `VISION_SOAK_TURNS` | 300 | Turns of the long chat |
| `VISION_SOAK_OUT` | the temp folder | Where `soak-live.log` and the CSV files go |
| `VISION_SOAK_HOLD` | 0 | Seconds to keep the test process alive at the end of each part, for dotnet-counters or a dump (it prints the pid) |

Every line it prints starts with `SOAK` (`Select-String '^SOAK' "$env:TEMP\soak\soak-live.log"` gives the report): a
`sample` line every 5 s, with the same names as Vision for macOS's soak so the two can be read side by side, `slowTurn`
and `stuck` lines, and a `---- summary ----` block after **Stop all** (growth per hour, UI lag percentiles, turn times,
wind-down and reopen times, the server's counts and errors). Samples also go to `vision-soak-samples.csv` and
`vision-soak-pty-samples.csv`. The test runner shows output only after a test finishes, so follow `soak-live.log`
while a part runs. The data folder (`VISION_HOME`), settings and secrets live in a throwaway folder, so nothing touches
`%APPDATA%\Vision` or Credential Manager. The fake server and the report lines are checked by the ordinary core tests
(`tests/Vision.Core.Tests/Soak`) on every OS.

### Layout

| Path | What |
|---|---|
| `src/Vision.Core` | The harness: OpenAI-compatible client, engine, tools, permissions, compaction, skills, plugins, importing from Claude Code, Cursor and OpenClaw, long-term memory, knowledge packs and Periscope capture, the subagent fleet, VT emulator, ConPTY, conversation log, chat naming |
| `src/Vision.App` | The WPF app |
| `src/Vision.Core/Launch` | vision:// links and what may be started from outside the window |
| `src/Vision.App/Views/Tray` | The notification-area icon, the launcher, its mic, and the questions links ask |
| `src/Vision.Windows` | The computer-use tools (screen capture and recording, UI Automation, input) |
| `tests/Vision.Core.Tests` | xUnit tests (Windows-only ones are skipped elsewhere) |
| `tests/Vision.App.Tests` | The app host against a fake model server and a scripted Guardian: task lists, /goal, turn phases and prompts, attachments, each chat's model, background agents, the glow, Guardian, vault; and the opt-in soak test |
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
