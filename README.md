# SSMP Test Harness

Automated, unattended in-game testing for [SSMP](https://github.com/Extremelyd1/SSMP) (Silksong Multiplayer).

A BepInEx plugin inside each Hollow Knight: Silksong instance connects **outbound** to a harness daemon on a
(headless Linux) server. Coding agents on that server drive the game instances via a CLI: load saves, host and
join SSMP sessions, run chat commands, inject input, read hero/enemy state, damage things, take screenshots, and
assert on structured `[SSMP-TEST]` log events. Scenarios are JSON files; results are a human summary on stdout, a
JSON report file and an exit code.

> Status: everything here compiles, and the daemon/CLI/scenario runner were exercised end-to-end against a
> simulated plugin on Linux. **The plugin itself has not been run in-game yet.** See
> [Known limitations](#known-limitations-and-unverified-parts).

## Architecture

```
 Windows gaming PC                                     Linux server
 ┌───────────────────────────────┐                     ┌──────────────────────────────────────────────┐
 │ Silksong instance A (pc-a)    │  HTTPS long-poll    │ nginx :443/:80                               │
 │  BepInEx                      │ ───────────────────▶│   /agent/  ──▶ harness serve 127.0.0.1:27960 │
 │   SSMP (hosts in-game server) │   (outbound only)   │   /        ──▶ 404                           │
 │   SSMPTestHarness plugin ─────┤                     │                                              │
 ├───────────────────────────────┤                     │ harness serve                                │
 │ Silksong instance B (pc-a-2)  │                     │   /agent/* game plugins (token)              │
 │   SSMP (client → 127.0.0.1)   │                     │   /api/*   local agents only                 │
 │   SSMPTestHarness plugin ─────┤                     │   optional: SSMPServer child process         │
 └───────────────────────────────┘                     │                                              │
          ▲ SSMP UDP 26960 (local, A↔B)               │ harness run / call / events  ◀── coding agent │
                                                       └──────────────────────────────────────────────┘
```

* **Plugin → daemon only.** The game PC opens no ports. The plugin says hello, then long-polls
  `GET /agent/poll` (held up to 25 s) for commands, posts results to `/agent/result` and pushes events in batches to
  `/agent/events`. All of it is plain HTTP(S) that nginx can reverse-proxy.
* **Daemon** (`harness serve`): listens on `127.0.0.1:27960` only. `/agent/*` requires the shared token
  (`X-Harness-Token`). `/api/*` is the local API for agents and refuses any request that arrives with
  `X-Forwarded-For`, `X-Real-IP`, `Forwarded` or `X-Forwarded-Host`, or from a non-loopback address (defence in
  depth if nginx is ever misconfigured to proxy more than `/agent/`).
* **Default SSMP topology:** two game instances on the same Windows PC. Instance A hosts SSMP in-game, instance B
  connects to `127.0.0.1:26960`. No firewall changes anywhere. Because the in-game host runs SSMP's server in
  process, server-side logs and `[SSMP-TEST]` server events appear in instance A's BepInEx log, which its plugin
  already captures.
* **Optional standalone SSMPServer** on the Linux box (started/stopped by the daemon, output captured as events).
  This needs UDP 26960 open inbound on the Linux box (nginx cannot route UDP by domain), so it is not the default.

### Why not build this into SSMPServer?

It was considered (SSMP already has a connection between game and server). Rejected because the harness must work
*before* SSMP is connected (main menu, loading a save, issuing the connect) and must keep reporting when SSMP's
networking is the very thing that is broken. A separate, boring HTTP channel stays independent of the system under
test.

## Repository layout

| Path | What |
| --- | --- |
| `SSMPTestHarness/` | BepInEx 5 plugin (netstandard2.1). Soft dependency on SSMP (reflection only). |
| `HarnessCli/` | `harness` console app (net9.0): daemon, scenario runner, ad-hoc client. |
| `SSMPTestHarness/Shared/` | Unity-free logic (UI row labels, geometry, ASCII grid) compiled into both; `harness selftest` tests it. |
| `scenes/`, `data/` | `scenes/all-scenes.txt` (census scene list), `data/bosses.json` (boss matrix table), `data/code-areas.json` (unit kind -> SSMP code areas for staleness), `data/tiers.json` (tier timings, sample windows, quick smoke set); shipped next to the binary. `tools/` generates them (`gen_scenes.py`, `gen_bosses.py`, `DllScan`). |
| `plans/` | Ready-made session plans (`plans/census-full.json`); shipped next to the binary. |
| `flows/` | Reusable, state-verified flows (`harness flow NAME`, list: `harness flows`). Shipped next to the binary. |
| `scenarios/` | Example scenarios (JSON with comments). `scenarios/common/` holds shared step lists. |
| `docs/nginx-ssmp-harness.conf` | Example nginx site (exposes only `/agent/`). |
| `docs/ssmp-harness.service` | Example systemd user unit for the daemon. |

## Building

```sh
dotnet build                 # whole solution; 0 errors expected
dotnet build -c Release SSMPTestHarness
dotnet publish -c Release HarnessCli -o ~/.local/share/ssmp-harness
```

The plugin build mirrors SSMP: package feeds in `nuget.config`, `Silksong.GameLibs` for game assemblies,
`BepInEx.Core` 5.4.21, `UnityEngine.Modules` 6000.0.50, `Hamunii.BepInEx.AutoPlugin`. To have builds copied into
your game, copy `SSMPTestHarness/LocalBuildProperties_example.props` to `LocalBuildProperties.props` (gitignored)
and set the `OutputDirectory` to `<game>/BepInEx/plugins/SSMPTestHarness`.

## Setup: Linux server

1. **Token.** `harness token` prints the shared secret (creating `~/.config/ssmp-test-harness/token`, mode 0600,
   on first use). `HARNESS_TOKEN` or `--token` override it. `harness token --regenerate` rotates it.
2. **Daemon.** `harness serve` (default `--listen 127.0.0.1:27960`). For a permanent service see
   `docs/ssmp-harness.service`. `harness run`/`harness call` also work without a daemon: they then host the hub
   in-process on the same address for the duration of the command (plugins reconnect to it within their backoff,
   at most 30 s), but a long-running daemon is faster and keeps event history.
3. **nginx.** Install `docs/nginx-ssmp-harness.conf` (adjust `server_name` and certificate paths). Only `/agent/`
   may be proxied. Long-polling needs `proxy_buffering off` and a `proxy_read_timeout` above 30 s. The example
   also serves `/agent/` on port 80 so `http://` works; drop that block if all PCs trust the HTTPS certificate.
4. **Ports.** Only nginx's 443 (and/or 80). If you use the optional standalone SSMPServer: UDP 26960 inbound too.

## Setup: Windows gaming PC

1. Install BepInEx 5 and SSMP as usual. Copy `SSMPTestHarness.dll` to
   `<Silksong>/BepInEx/plugins/SSMPTestHarness/`.
2. Start the game once to generate `BepInEx/config/ssmp-test-harness.cfg`, then set:

   | Section / key | Value |
   | --- | --- |
   | `General.Enabled` | `true` (default `false`: this is a remote-control surface) |
   | `Connection.ServerUrl` | e.g. `https://ssmp-harness.atlas.internal` (or `http://...`) |
   | `Connection.Token` | output of `harness token` on the server |
   | `Connection.InstanceName` | e.g. `pc-a` (default: machine name) |
   | `Connection.CertificateSha256` | optional: pin the server certificate (see below) |
   | `Connection.Transport` | `Auto` (default), `UnityWebRequest` or `HttpClient` |
   | `Events.PushLogs` | `Warnings` (default), `SsmpTestOnly` or `All` |
   | `Events.DebugLogMatch` | regex (default empty = off): SSMP Debug log lines matching it are also pushed to the daemon; runtime command `events/debug-log` |
   | `General.FpsCap` | `60` (default): while the harness is active, vSync is turned off and `Application.targetFrameRate` is capped to this (test instances share a PC); `0` = off, game settings untouched. Runtime only (nothing written to the game's settings), re-applied on scene load and every 2 s if the game resets it, original values restored when set to 0. Env override `SSMP_HARNESS_FPS_CAP`; runtime command `perf/fps-cap` |
| `General.KeepRunningInBackground` | `true` (default): keeps running unfocused (needed for two instances) |
   | `General.AllowCheats` | `true` (default): allows `hero/set`, `hero/damage`, `entities/damage`, `scene/load`, `time` |

3. **No firewall changes are needed on the PC** (all connections are outbound).

**TLS.** The plugin uses `UnityWebRequest`, which validates certificates with the platform TLS stack, i.e. the
Windows certificate store: install your internal CA certificate into *Trusted Root Certification Authorities*.
If you cannot, set `CertificateSha256` to the SHA-256 fingerprint of the server's certificate
(`openssl x509 -in ssmp-harness.atlas.internal.crt -noout -fingerprint -sha256`); exactly that certificate is then
accepted instead. **Plain http:** Unity 6 players can be built to refuse insecure `UnityWebRequest`s. If the game
does, the plugin (in `Auto` mode) falls back to .NET `HttpClient` for that session, logging a warning.

**Instance names.** The name in the config applies to every process using that BepInEx install. Override per
process with the command-line argument `--harness-instance=<name>` or the environment variable
`SSMP_HARNESS_INSTANCE`. If two live processes claim the same name, the daemon renames the second one to
`<name>-2` (the example scenarios default to `pc-a` and `pc-a-2` for exactly that case; pin names explicitly if
you want the host/client assignment to be deterministic).

### Running two instances on one PC

What is known and what is not:

* Silksong is a Steamworks game. Launched directly (not through Steam), such games usually ask Steam to relaunch
  them unless a `steam_appid.txt` containing the app id is next to the executable. Silksong's app id is
  **1030300** (check on SteamDB). With that file and Steam running, launching
  `Hollow Knight Silksong.exe` twice is the usual way to get two instances. **Not verified for Silksong.**
* Unity can be built with "force single instance"; if Silksong is, a second instance will not start and you need
  two PCs (or a VM) instead. **Unknown.**
* Both instances share the same save directory. Use different save slots (`hostSlot` / `clientSlot` scenario
  vars). With SSMP's full synchronisation the client plays on the host's save anyway.
* Unfocused windows: the plugin sets `Application.runInBackground = true` and disables InControl's
  `SuspendInBackground`, so the unfocused instance keeps simulating and receives injected input. Real keyboard
  input only reaches the focused window, which is fine for unattended tests.
* Running two PCs instead works the same way; set `connectAddress` to the host PC's LAN IP and allow UDP 26960 on
  the host PC.

Example launch (PowerShell, from the game folder):

```powershell
Set-Content steam_appid.txt 1030300
Start-Process ".\Hollow Knight Silksong.exe" -ArgumentList "--harness-instance=pc-a"
Start-Process ".\Hollow Knight Silksong.exe" -ArgumentList "--harness-instance=pc-a-2"
```

### PC launcher agent (start/stop games and install kits remotely)

`pc/ssmp-launcher.sh` (Git Bash on the PC, setup in `pc/README.md`) long-polls `/agent/launcher/` with its own token and
runs only allowlisted actions, so nobody has to start/kill games or unzip kits on the PC by hand. Server side:

```sh
harness launcher-token                     # create/print the launcher token (separate from `harness token`); enables /agent/launcher/
harness pc status                          # launcher online? instances running/connected, installed kit per profile
harness pc start all | pc stop pc-a | pc kill all | pc restart pc-a-3
harness pc capture-launch                  # store the command line of a game that was started by hand (e.g. via Gale)
harness pc deploy latest --restart         # stop all -> install the kit -> start all -> wait for the new plugin commit -> verify
harness pc deploy latest --profile p2 --restart   # only the instances of mod profile p2
harness pc wait-connected [--commit C] [--timeout S]
```

`pc stop` first sends `game/quit` through the plugin, then the launcher waits `--grace` seconds (45) and kills only if the process
is still alive. Kits are read from `HARNESS_KIT_DIR` (default `/srv/workspace/repos/SSMP/dist`; only names matching
`ssmp-test-kit-<hex>-<hex>.zip` or `latest`), the launcher script from `pc/` next to the binary. Local API (loopback only):
`GET /api/launcher`, `POST /api/launcher/{pc}/command`, `GET /api/launcher/{pc}/command/{id}?wait=S`, `GET /api/launcher/kits`.
Security model: launcher token separate from the plugin token (the daemon refuses an identical pair and keeps the launcher
endpoints disabled until `harness launcher-token` exists), fixed action allowlist, validated names, kit sha256 + zip-entry
validation (zip-slip safe) on the PC, kills only processes with the instance's own `--harness-instance=` argument, `/api`
stays local-only. No nginx change is needed (`/agent/` already covers `/agent/launcher/`).

## Several copies on one PC (game 1.1.33502 and later)

The game holds a mutex (`...SingleInstanceMutex-Default`, name not confirmed) and a second copy quits within seconds. With the harness enabled and
`General.ReleaseSingleInstanceLock` (default `true`), the plugin closes that handle in its own process at start, and tries once more 5 s later if it
found none. The event `single_instance_lock` (also in `LogOutput.log`) says `found`, `closed`, `name`, `mutants` (all named mutexes of the game),
`error` and `secondsAfterStart`. Every copy but the last one started must have the plugin, enabled, and must be past that point before the next starts.

## Using the CLI (for agents)

> **Agents: prefer flows + `harness status` over screenshots.** Screenshots cost many tokens and need
> interpretation; every flow verifies its outcome through game/SSMP state and `[SSMP-TEST]` events and fails with
> the assertion that did not hold. When a scenario/flow step fails, a small screenshot of the involved instances
> is saved next to the report (path in the report and one stdout line) for humans; you rarely need to open it.

```sh
harness status                                      # one cheap line per instance (state, scene, hero, SSMP, saves)
harness flow host --instance pc-a --var slot=1      # main menu -> multiplayer menu -> host on slot 1 -> in game
harness flow join --instance pc-a-2 --var slot=2    # main menu -> multiplayer menu -> join 127.0.0.1 -> in game
harness flow to-main-menu --instance pc-a           # leave everything, back to the main menu
harness flow smoke-solo --instance pc-a             # standard single-instance regression run
harness flows                                       # list flows and their vars
# a test session, bracketed by the save guard:
harness flow save-integrity --var mode=baseline     # FIRST: hash the PC's save folders
harness flow entity-coverage-sweep                  # e.g. sweep the default scene list with both instances
harness flow save-integrity                         # LAST: single-player folder unchanged? (exit 1 if not)
harness instances                                   # connected game instances (needs a running daemon)
harness call pc-a status                            # one command, JSON response, exit 0 if ok
harness call pc-a scene/load '{"scene":"<scene>","gate":"left1"}' --timeout 60000
harness call pc-a ui/list                           # clickable UI elements by text
harness call pc-a ui/click '{"text":"YES","exact":true}'
harness call pc-a screenshot --out shot.jpg          # last resort (640 px wide, jpg q60 by default)
harness call pc-a-2 ssmp/command '{"text":"/tp Host"}'
harness events --source pc-a --kind ssmp-test --follow   # newest events, then follow; current process only (--all-processes)
harness map --full                                  # whole room: ruler, numbered gates, lettered enemies, standable floors
harness crashes [latest|FILE]                       # crash/log reports the plugins sent at startup
harness ssmp-server start --port 26960              # optional standalone server
harness ssmp-server input "list"                    # console command (leading slash optional)
harness run scenarios/teleport.json --instance host=pc-a --instance client=pc-a-2 --var clientScene=<scene>
harness validate scenarios/*.json
```

`harness status [instance]` prints e.g.
`pc-a: PLAYING | Bone_01 | hero (31.2,8.4) hp 5/5 atBench | ssmp connected as Host (1 others) hosting sceneHost | saves=multiplayer`
(`atBench`: sitting on a bench; `noInput`: hero not accepting input otherwise; `DEAD`: use `hero/respawn-wait`;
`god`: `hero/godmode` is on; `events suppressed N dropped M` when the plugin's repeat limiter collapsed log lines or
events could not be delivered).

Token accounting: every report has a `screenshots` block (`count`, `sizes`, `estImageTokens`, per image `role`,
`width`, `height`, `reason`, `path`), estimated with Anthropic's approximation `width*height/750` tokens per image,
and `run`/`flow` print it as one line, e.g. `Screenshots: 1 (640x360), est. image tokens: 308 (w*h/750)`.
`harness call <i> screenshot` prints the same estimate on stderr. Text output is estimated too, as characters / 3.5
(a heuristic, not a tokenizer): `run`/`flow` print `Output: N chars, est. text tokens ≈ M (chars/3.5 estimate)`
and store it in the report's `textOutput`; `harness map` and `harness status` print it on stderr.

`harness run` prints one line per non-skipped step (skipped ones with `--verbose`) and a summary, writes a JSON report (`--report FILE`, default
`~/.local/state/ssmp-harness/reports/<scenario>-<utc timestamp>.json`, directory overridable with
`HARNESS_REPORT_DIR`; failure screenshots go to its `screenshots/`; never relative to the current directory) and exits with **0** (all passed), **1** (a scenario failed) or
**2** (usage error, invalid scenario, daemon unreachable). Environment: `HARNESS_DAEMON` (default
`http://127.0.0.1:27960`), `HARNESS_LISTEN`, `HARNESS_TOKEN`, `SSMP_SERVER_PATH`.

### Flows

**One game per save slot and hosting port.** The games of a PC share the save folder. `ssmp/connect`, `ssmp/host` and `save/load` are refused (`slot_in_use`) when another connected game of that PC has the slot loaded, or used it last within the past 10 minutes (between leaving and rejoining); a host is refused on a port another game hosts. A game may always take its own slot again. Who used what: `~/.local/state/ssmp-harness/slot-locks.json` (`HARNESS_SLOT_LOCKS`). `world-flag-batch` refuses before writing when `rejoinSlot` is not the slot the late joiner has loaded, or `port` not the host's. This is the CLI's check: calls that go to the daemon without the CLI are not covered.

`flows/*.json` are reusable step lists (same schema as scenarios) for the sequences agents need all the time. Run one
with `harness flow <name> [--instance NAME] [--var k=v]...` (instance defaults to the only connected one; flows
marked `"multiInstance": true` such as `two-player-up` take instance names from vars instead): it runs
like a one-step scenario, writes a report (`<report dir>/flow-<name>-<ts>.json`) and prints a single line
(`PASSED flow host on pc-a (21.4s)  report: ...`, failures add the failing step and assertion); exit codes as for
`run`. Every flow checks its result through `status`, `ssmp/status` and events, with timeouts; none uses screenshots.
`harness flows` lists flows with their vars; `harness flows NAME` shows a flow's notes and every var it really uses
(including those of included flows). A `--var` that the flow (or scenario) does not reference is rejected with the
list of valid names instead of being ignored.

| Flow | Vars (defaults) | Does / verifies |
| --- | --- | --- |
| `to-main-menu` | | From anywhere: release inputs; from `PLAYING`/`PAUSED`/`CUTSCENE` outside a scene transition `menu/main` (save); still not at the main menu (e.g. stuck in `EXITING_LEVEL`): `game/force-menu`; `ssmp/disconnect stopServer=true`; close SSMP's multiplayer menu. Waits for `MAIN_MENU`, not connected, not hosting, menu closed, and `ssmp.saveFolder != "multiplayer"` (with SSMP's `SeparateMultiplayerSaves` the default folder is active again; SSMP also logs `save_location_changed active=default`). |
| `open-multiplayer` | `importAnswer=skip` (`yes`\|`no`\|`skip`) | At the main menu, `ssmp/open-menu` (SSMP's own "Start Multiplayer" handler, no menu navigation). Waits for `multiplayerMenuOpen` and, with separate saves, `saveFolder == "multiplayer"`. If SSMP shows its one-time "copy your saves" dialog (`save_import_prompt` event) it is answered via `ui/click` YES/NO, or left open (`skip`). The menu's tab content loads asynchronously, so the flow returns only after `ui/wait` saw the UI stable (and CONNECT/HOST present). |
| `host` | `slot=1`, `username=Host`, `port=26960`, `fullSync` (unchanged), `importAnswer` | `to-main-menu` → `open-multiplayer` → `ssmp/host path=ui` (SSMP's Host-button handler; save folder gating; SSMP's slot selection, slot picked) → waits until connected and hosting → `get-controllable` (an empty slot starts a new game) → verifies `PLAYING` in a gameplay scene, hero present, connected and hosting, menu gone. With separate multiplayer saves the slot must hold a save in the *multiplayer* folder (`importAnswer=yes` on first use, or `/mpsaves import`); otherwise the step fails with `slot_unusable` and backs out of the slot screen. |
| `join` | `address=127.0.0.1`, `port=26960`, `username=Client`, `slot=2`, `importAnswer`, `joinNewGame=false`, `adoptStory=""` (`on`\|`off`) | Own saves: after `open-multiplayer` runs the chat command `/joinslot {slot}` (works offline, per-instance setting, no launch argument needed) and asserts `join_slot_set`; with `adoptStory` also `/adoptstory` (`adopt_story_set`). Then `ssmp/connect path=ui`, connected, and asserts `join_slot_selected` (slot, source `argument`\|`setting`) and `world_overlay_applied` (phase `slot_loaded`; with `adoptStory` also `story_bundle_overlay`). `joinNewGame=true` (empty slot, new game): `get-controllable`; otherwise (existing save, e.g. the imported copies in slots 2-4 of the multiplayer folder) `stand-up`. |
| `stand-up` | | Waits for gameplay with a hero; if `hero.atBench`, presses right (once more if still sitting); waits until `acceptingInput` and not at the bench. After hosting/joining the hero usually spawns sitting on a bench. |
| `walk-test` | `walkMs=1500` | `stand-up`, then holds right, then left; asserts the hero's x increased, then decreased. Needs room both ways. |
| `difficulty` | `preset=assist` (`normal`\|`easy`\|`assist`\|`story`\|`reset`) or `setting` + `value` | `/difficulty <preset>` or `/difficulty set <setting> <value>`; asserts `difficulty_set` (source command, preset matches; `reset` → `normal`) and, when connected, `difficulty_applied`. |
| `load-scene` | `scene=Bone_04`, `gate=left1` | `scene/load`, waits until the scene is entered, then `stand-up`. |
| `smoke-solo` | `slot=1`, `importAnswer=skip`, `scene`, `gate` | **Standard single-instance regression run**: reset → host (fullSync) → stand-up → walk-test → difficulty assist → `hero/damage` 2 ⇒ `damage_taken` raw 2 applied 1 → difficulty reset → load-scene Bone_04/left1 → `entities` count > 0 → to-main-menu with `save_location_changed active=default`. |
| `reset` | | `input/clear`, time scale 1, `/difficulty reset` (sent while still connected, so the server gets it), then `to-main-menu`. |
| `quit` | | `game/quit`, then waits until the instance's harness session is gone (the plugin says goodbye). |
| `enter-game` | `slot=1` | Into gameplay without SSMP: at the main menu opens SSMP's multiplayer menu (switches to the multiplayer save folder), asserts `saves=multiplayer` (`assert-saves-multiplayer`) and loads `slot` from THAT folder (`save/load`; never the single-player folder); in game it loads nothing. Then `stand-up`. Used by scenarios that only need gameplay (`smoke`, `nav-smoke`). |
| `check-pair` | `hostInstance=pc-a`, `clientInstance=pc-a-2`, `hostUsername=Host`, `clientUsername=Client` | Both connected, host still hosting, each lists the other in `ssmp/players`, and the host is still connected 2 s later (catches a join that silently kicked the host's own client). Usernames not given default to each instance's own SSMP username (`ssmp/status`), as in `same-scene`, `sync-check`, `health-scaling-check`, `disconnect-handover`, `boss-death-respawn` (the `*-up`, `host` and `join` flows now default to the instance's own SSMP settings name too; pass `username` only to override it). |
| `own-save-join-check` | `hostInstance`, `clientInstance`, `hostSlot=1`, `clientSlot=2`, usernames, `port`, `worldKey=defeatedMossMother`, `personalKey=geo`, `preload=true`, `adoptStory=""`, `joinNewGame=false` | Host on `hostSlot` (fullSync); with `preload` the client opens the multiplayer menu (multiplayer save folder only), `save/load` its own `clientSlot` and reads `worldKey` and `personalKey` via `playerdata/get` (asserts the client's world value differs from the host's); `join` with `/joinslot clientSlot`; asserts `join_slot_set`, `join_slot_selected`, `world_overlay_applied`, `world_baseline_captured` (and `world_overlay_diff` for the key, optional, rate limited); `check-pair`; then `worldKey` equals the host's on both (waitFor), the host's values unchanged, and the client's `personalKey` still its own pre-join value (without `preload`: only that it is not the host's value). Needs the live game. |
| `two-player-up` | `hostInstance=pc-a`, `clientInstance=pc-a-2`, `hostSlot=1`, `clientSlot=2`, `hostUsername=Host`, `clientUsername=Client`, `port=26960`, `importAnswer=skip`, `controllableTimeoutMs=180000` | `host` on hostInstance (fullSync), `join` on clientInstance to 127.0.0.1, then `check-pair`. Runs across two instances: `harness flow two-player-up --var hostUsername=Saltymate8 --var clientUsername=Fiance` (no `--instance`).  Also takes `joinNewGame` and `adoptStory` (passed to `join`). |
| `get-controllable` | `controllableTimeoutMs=180000` | Until gameState `PLAYING`, not `Opening_Sequence`, hero present and accepting input (or on a bench), via `waitFor` + `meanwhile`: during a cutscene (gameState `CUTSCENE` or scene `Opening_Sequence`) `cutscene/skip` (the game's own skip, up to 3 runs), then as a fallback 3 Submit presses of 200 ms and one 2.5 s hold; in the opening lock of `Tut_01` (control relinquished, no input; health reads full there) holds Cast (bind) 1.5 s and never presses Submit or takes control back (the same rule in `stand-up`, `load-scene` and `hero/regain-control`, which refuses there unless `allowOpening=true`); then `stand-up`. `host` and `join` end with it (with full sync a new player starts a new game). |
| `same-scene` | `hostInstance`, `clientInstance`, `scene=""`, `gate=""`, `hostUsername`, `clientUsername` | Host runs `load-scene` (if `scene` is set and the host is not there yet: a reload can make the client scene host), `/set allowteleport true` and client `/tp {hostUsername}` (both skipped if they already share a scene); waits until both are in the scene and the host lists the client as in its scene. |
| `sync-check` | same as `same-scene`, `damage=5` | `same-scene`, then the baseline: both `entities` lists hold the same ssmpIds with equal hp (`sameItems`), the target's hp unchanged across two polls and no `health_scaled` event from either instance for 1.5 s (SSMP rescales hp when a player enters); the client hits the first SSMP-synced entity in the host's list (whoever is scene host) → within 2 s both show exactly the hit's `hpAfter`; the host hits it → equal on both within 2 s. |
| `health-scaling-check` | same as `same-scene`, `enemyPercent=50`, `leaveScene=""`, `leaveGate=""`, `thirdInstance=""`, `thirdUsername=Third`, `players=2` | `/set enemyhpscaling true`, `enemyhppercent`, `hpscaledown true`; `same-scene`; `/enemyhp` on both → `health_scale_state` players 2, `enemyFactor` ≈ SSMP's `1 + enemyPercent/100 * (players - 1)` (3 players: `--var thirdInstance=pc-a-3 --var players=3`; the third joins via `same-scene` and its hp must match too), `isHost` as `ssmp/status isSceneHost` says (SSMP may make the client scene host); hp equal on both. Client leaves (`scene/load leaveScene/leaveGate`, or walks out through `gate`) → host `health_scaled` players 1 factor 1 with `newHp ≈ round(oldHp / oldFactor * factor)` ±1 (an entity damaged earlier keeps its hp fraction), `/enemyhp` → factor 1. |
| `boss-start` | `scene=Tut_03`, `gate=left1`, `bossName=""`, `battleScene=Battle Scene\|Boss Scene`, `world=""` (`normal`\|`blackthread`), `god=false`, `enterX=""`, `enterY=""`, `enterWalk=-3`, `waitMs=8000`, `otherInstance=""`, `serverReset=false`, `resetId=Battle Scene`, `defeatedFlag=""`, `stagingScene=Bay_01`, `stagingGate=left1` | Takes `playerdata`/`scenedata` diff snapshots named `boss-start` (also the undo mark), optionally sets `PlayerData.blackThreadWorld` (multiplayer save folder only; the old value goes to the undo log) and god mode, with `serverReset=true` resets the fight on the server (`/worlddata set <scene> "<resetId>" false`; with `defeatedFlag` `/worlddata set pd <flag> false <player>` for the players of `on` and `otherInstance`; `world_data` with the previous values printed) and the same locally on both (undo log), loads the scene (unless already there and the world was not changed); with `otherInstance` makes `on` the SCENE HOST (fights start only when the scene host walks in: if not, the other instance goes to `stagingScene`, `on` re-enters, the other follows) and logs the scene host; prints one line per FSM of the battle-scene objects and of `bossName` (`path [fsm] state: EVENT -> State, ... \| global: ...`; `fsm/list` snapshot `boss-enter`), lists the boss entity; with `enterX`: `hero/set {x: enterX, y: enterY (give it, e.g. Tut_03 `enterY=20` → arena floor 17.6; default current y + 2), snapToFloor}` (nearest floor to y, not a pit below) (a walk from the gate can be blocked, e.g. by the Tut_03 wall at x≈83), then walks `enterWalk` units; polls up to `waitMs` until a battle-scene or boss FSM left its state at entry; prints the changes, `fight started: 1\|0` (battle-scene or boss FSMs) and `bossHp`: the `bossName` entities (hp) on `on` and `otherInstance`. Then try `fsm/send`. **Repeatable fights** (`restore=true`, default): the first start in a game session records the fresh state as snapshot `boss-fresh-<scene><world>` (PlayerData, SceneData of the scene, and with `fsm/full-snapshot` every FSM's state and variables of the scene); later starts reset everything that differs (`playerdata/restore`, `scenedata/restore`, `fsm/restore`; the printed lines say what it had to reset, e.g. a Battle Scene `Activated` bool or the `[Re-Encounter]` FSM state), reload the scene, and reset only FSMs matching `restoreFsmMatch` (default `Battle Scene\|Boss Scene\|Re-Encounter\|Gate\|Door\|Boss\|Encounter`; the rest is listed as `not reset`). PlayerData noise (health, silk, geo, positions, times) is ignored. All of it is undoable: `boss-restore` reverts the PlayerData/SceneData sets (`playerdata/undo`) and the FSM resets (`fsm/undo`). `restore=false` disables it. Repeat starts (restore) and `serverReset`: the local reset also resets the LOADED item (`scenedata/set` live), because the old scene writes its live value (e.g. BattleScene `completed`) back into SceneData when it is left; after the reload the flow prints the live value of `{scene}|{resetId}` and fails if it is not false before walking in. |
| `boss-restore` | `save=false`, `hostSlot=1`, `hostUsername=Host`, `clientSlot=2`, `clientUsername=Client`, `port=26960`, `snapshot=boss-start`, `otherInstance=""`, `serverScene=""`, `serverId=Battle Scene`, `serverValue=true`, `defeatedFlag=""`, `defeatedValue=true` | Prints PlayerData/SceneData changes since the snapshot, reverts every `playerdata/set`/`scenedata/set` made since then (`playerdata/undo`, also on `otherInstance`; changes the game made itself are only printed) and turns god mode off. Server side, each only if given: `/worlddata set <serverScene> "<serverId>" <serverValue>` and `/worlddata set pd <defeatedFlag> <defeatedValue> <player>` for both players. Reload the scene afterwards. The restores are in memory only and are lost if the game quits without saving: `save=true` then sends `otherInstance` to the main menu (saves), `on` re-hosts (`host`: main menu with save, host on `hostSlot`) and `otherInstance` rejoins (`join`). Use it at the end of a boss test session. |
| `boss-defeat-shared` | `hostInstance`, `clientInstance`, `scene=Tut_03`, `bossName`, `defeatedFlag`, `killer=scenehost` (`nonhost`), `damage=200`, `hits=20`, `timeoutMs=30000` | Both in `scene` (e.g. after `boss-start serverReset=true otherInstance=...`); logs the scene host; the killer hits the boss (`entities/damage`, ignoring invulnerability) until it is dead; the server must log `boss_defeat_shared` with `flag=defeatedFlag` and the flag must be true on both. A boss with phases or a scripted death may not die from damage alone. |
| `boss-candidates` | `bossPattern=defeat\|boss\|killed` | Read-only: prints PlayerData bool (and int) fields matching the pattern as `name = value` lines (`false` = not defeated), to pick a live boss. Arenas may also depend on `scenedata/get`. |
| `three-player-up` | `thirdInstance=pc-a-3`, `thirdSlot=3`, usernames default to each instance's own SSMP settings name, rest as `two-player-up` | Host + join + join, then `check-pair` with the third player (everyone lists everyone, earlier players still connected). The third game instance is SSMP slot 2, i.e. `pc-a-3`. `check-pair` takes optional `thirdInstance`/`thirdUsername`.  Also takes `joinNewGame` and `adoptStory` (passed to `join`). |
| `entity-coverage-sweep` | `hostInstance`, `clientInstance`, `thirdInstance=""`, `scenes=""` (`A,B:gate`), `sceneFile=coverage-default.txt`, `startAt`, `maxScenes=0`, `settleMs=3000`, `god=true`, `safeScene=Bay_01`, `safeGate=left1`, `allowMemory=false`, `autoRecover=false`, `maxRecoveries=2`, `registry` | **Built-in** (code, not steps). For each scene: host `scene/load`, clients `scene/load` the same scene+gate (no `/tp`), wait until all are there and exactly one is scene host, settle, `/netstats`, two `entities {details}` samples 1 s apart per instance, `perf`. Records synced/unsynced counts, UNSYNCED HealthManagers (no ssmpId: name, path, hp, components, FSMs, whether SSMP's entity-registry.json knows the name), ssmpId set differences vs the host, hp differences, position differences > 1.5 units in both samples, deduplicated new warning/error log lines, "Ignoring entity registry entry" warnings, `scene_host_transfer` / `test_events_suppressed` / `entity_id_collision` / `black_thread_hp_kept` / `entity_repeated_death` / `entity_health_remote` (dropped only) / `save_slot0_blocked` / `teleport_refused` events (counts of id collisions, hp kept and dropped health updates as table columns), fps and SSMP net stats (rtt, entities, entity packets/s). A failing scene is recorded and skipped. After every scene the session is checked: an instance gone, at `MAIN_MENU` or with SSMP not connected (e.g. a server timeout) stops the sweep at once ("SESSION LOST at <scene>", the row is `session-lost`) and prints the resume command (`--var startAt=<scene>`); `autoRecover=true` runs `two-player-up` / `three-player-up` instead and retries that scene (up to `maxRecoveries`). Prints one row per scene; `<report dir>/coverage-<ts>.md` (table + TODO list of unsynced types for the SSMP side + per-scene details) and `.json`, rewritten after every scene. `Memory_*` scenes are skipped unless `allowMemory=true` (leaving one left a client stuck in `EXITING_LEVEL`); at the end every instance loads `safeScene`. Default list `scenes/coverage-default.txt` (27 rooms, one per area incl. Act 3; a missing gate falls back to the room's first gate in the game itself). The header (console and report) lists the state of every OTHER connected instance (game state, scene, transition, unresponsive); a change is printed after the row where it happens, so a stuck instance that slows the fps columns is visible. |
| `census` | `instances`, `sceneFile=all-scenes.txt`, `scenes`, `includeUnverified`, `includeExcluded`, `startAt`, `maxScenes`, `retryFailed`, `out`, `settleMs`, `loadTimeoutMs`, `sceneWatchdogMs=60000`, `includeUnloadable`, `retryUnloadable`, `reaggregate` | **Built-in**, concurrent room census, see *Comprehensive validation*. Load watchdog: a scene that hangs the loader is aborted (to-main-menu + the plan's rebring steps), recorded as `unloadable` (not a failure) and skipped on resume; known hangers (`*_boss`, `*_caravan`, `*_festival`, `*_pre`) are in `scenes/unloadable-scenes.txt` (opt-in). Entities are split active / inactive (pooled `(Clone)`) in `census.json`/`census.md`; fps is sampled after the settle period; `reaggregate=true` rewrites the reports from the recorded scenes. `--retry-failed` of `harness session` re-runs the failed scenes of a finished census step. |
| `entity-type-check` | `type`, `hostInstance`, `clientInstance`, `census`, `scene`, `observeMs`, ... | **Built-in**, one entity type between two instances, see *Comprehensive validation*. |
| `ensure-usernames` | `instances`, `names` | **Built-in**: unique SSMP settings usernames (empty/duplicate -> `Player<n>`, saved via `ssmp/username`). The `uniqueUsernames` scenario step does the same inside two/three/four-player-up; `gen-plan` bring-up starts with it. |
| `four-player-up` | `hostInstance`, `clientInstance`, `thirdInstance`, `fourthInstance=pc-a-4`, `*Slot` (1-4), `*Username` | Host + 3 clients (pc-a..pc-a-4), unique usernames first, then check-pair for each client. |
| `third-player-join` | `instance=pc-a-5`, `slot=5`, `port=26960`, `hostInstance`, `clientInstance`, `username`, `joinNewGame=false` | Joins one more game into a RUNNING session (also the 4th..8th): check-pair, join on `instance` only, check-pair with it. |
| `world-flag-batch` | `mode=world\|personal\|items\|pitems`, `hostInstance`, `clients`, `keys`, `rejoin`, `rejoinSlot`, `saveMerge=true`, `saveRestoreCheck=true`, `adoptStory=false` | **Built-in**, batch of world/personal flags or scene items, see *Comprehensive validation*. With a rejoin and `saveMerge` the late joiner also saves and its slot file is verified with `save/read` (see below). |
| `save-integrity` | `mode=verify` (`baseline`), `name=default` | **Built-in.** `baseline`: `saves/hash` of the PC's default and multiplayer save folders stored in `<report dir>/save-baselines/<machine>-<name>.json`. `verify`: any changed/added/removed file in the DEFAULT (single-player) folder fails (exit 1); multiplayer-folder changes are listed as info. **Bracket every session: `harness flow save-integrity --var mode=baseline` first, `harness flow save-integrity` last.** |
| `world-sync-check` | `actorRole=nonhost` (`host`, `both`), `worldData=true`, `serverSetCommand=""`, `scene`, `gate`, `key`, `kind=scenedata` (`playerdata`), `keyScene=${scene}`, `notDone=false`, `done=true`, `action=hit` (`interact`, `pickup`), `x`, `y`, `count=3`, `side=auto`, `aim=auto`, `timeoutMs=10000`, `key2`/`action2`/`x2`/`y2` (default: key/action/x/y), `observeOnly=false`, `observeMs=30000` | Snapshot + undo mark on both; on the server first (its stored world data overrides local values on scene entry): with `worldData=true` SSMP's admin `/worlddata set <keyScene> "<key>" <notDone>` (playerdata: `/worlddata set pd <key> <notDone> <player>` for both players) via `ssmp/command` on the host, or `serverSetCommand` instead; `world_data` is printed (optional: an SSMP without `/worlddata` falls back to the local set), then both set `key` to `notDone` locally, reload the scene (host first); reads `isSceneHost` and picks the actor: the instance that is NOT scene host (`nonhost`), the scene host (`host`), or both in turn (`both`, the second with key2/x2/y2/action2); logs who was scene host at action time; the actor is put onto the floor near (x, y) (`hero/set snapToFloor`; a new-game character cannot climb there) and does `hero/act` at (x, y) (`aim=auto`: up for a target overhead, e.g. a lever); then separately (`scenedata/get id`: the live item value): `key` reads `done` on the actor (else "action failed locally"), then on the observer (else "sync failed": changed on the actor only); SSMP must log `save_update_relayed` outcome `broadcast` (server, in the host's game) and `save_update_received` (observer, same key and scene), both searched from a mark taken before the actor moves (not from the action step); the actor's `save_update_sent` is only a warning (skipped step; SSMP may log a non-host's progress as `save_update_skipped`, which is then printed). Then `playerdata/undo` on both (runs even after a failure: `keepGoing`). Find keys with `scenedata/list-candidates`. `observeOnly=true`: snapshot both, wait `observeMs` while you act by hand, print both instances' changes. |
| `disconnect-handover` | `scene=Bone_04`, `gate`, usernames, `clientSlot=2` | `same-scene`; the host re-enters the scene so the CLIENT becomes scene host; the client disconnects → server `scene_host_transfer` side=server reason=disconnect newHostName=host, `player_disconnect` wasSceneHost=true, host-side `scene_host_transfer` becameHost=true with no entity still `activeClient`, host `isSceneHost`; then the client rejoins (`join`) and `sync-check` (damage 5) passes.  Rejoin goes through `join` (`/joinslot`; also `joinNewGame`, `adoptStory`). |
| `boss-death-respawn` | `hostInstance`, `clientInstance`, `victim=<hostInstance>`, `scene=""`, `gate=left1`, `amount=20`, `timeoutMs=30000`, `hostUsername`, `clientUsername` | Death and respawn in a room with enemies: (with `scene`) `same-scene`, god mode off and full HP on the victim, `hero/damage amount source=enemy` (lethal), `local_death` (printed), then within `timeoutMs` the victim is PLAYING in the respawn scene with full HP; a `death_respawn_stuck` event fails the flow with its details. If the victim was scene host, the server's `scene_host_transfer` events must show reason `death` with the other player as new host (away) and the victim as scene host of its respawn scene again (back). |
| `take-hit` | `preset=""`, `amount=2` (empty: the hitbox's damage), `source=enemy` | Difficulty check without waiting for an enemy to attack: optional `difficulty preset`; the profile from the newest `difficulty_applied` event; god mode off; `hero/damage source=enemy` (the nearest enemy hitbox as damage source, amount = its `damageDealt` unless given); `damage_taken` must show `raw` = requested and `applied` = max(1, floor(raw × damageTaken)) capped at `maxHit` (if > 0), and `hpAfter = hpBefore − applied`, and the hero's health (status before/after) must drop by that expected amount. With the normal profile SSMP logs no `damage_taken` (yet): the health drop alone is the evidence. |
| `goto-gate` | `gate=right1` | `stand-up`, `hero/goto {gate}`, asserts the scene changed and the hero is back in gameplay. |

Use flows from scenarios with `{"include": "flow:host", "with": {"on": "host", "slot": "${hostSlot}"}}` (see
*Scenario format*); `scenarios/common/bringup.json` is built that way. Flows look for `HARNESS_FLOWS`, then
`./flows`, then `flows/` next to the binary.

## Comprehensive validation (every enemy, boss and world flag)

Goal: prove over several unattended sessions that every enemy type, boss and world flag syncs. A cheap driver agent only
runs commands and reads one-line-per-step output; the work is done by `census`, `entity-type-check`, `world-flag-batch`
and the session runner. Nothing here needs screenshots. Never run it against a live test session you do not own: it
loads scenes, kills enemies and sets world data (all in the multiplayer save folder; bracket with save-integrity).

### Session runner: `harness session PLAN.json`

```sh
harness session plan.json                 # run; state in <report dir>/sessions/<plan>.state.json
harness session plan.json --resume        # after a crash/restart: finished steps are skipped, running ones re-run
harness session plan.json --resume --retry-failed   # also re-run failed/timed-out/skipped-dead steps
harness session plan.json --pairs pc-a:pc-a-2,pc-a-3:pc-a-4   # replace the plan's pool of pairs
harness session plan.json --tier quick|normal|full            # regenerate a gen-plan plan for another tier (also --no-ledger, --no-skip-up)
harness session plan.json --only ent-003-Mossgrub,ent-004-Aknid --var k=v --state FILE --out DIR --dry-run
```

Console: one line per step, `[done/total] PASS|FAIL|TIME|ERR|SKIP [unit] name  seconds  evidence`, a `!` line with the first
issue on failures. Final report `<state dir>/<plan>.report.md` + `.json` (steps, status, evidence, issues, per-unit fps, dead
instances). Exit 0 all passed, 1 failures, 3 default save folder changed (aborts).

Plan (JSON with comments): `name`, `vars` (`${name}` interpolation in every step string, overridable with `--var`),
`defaults` `{timeoutMs, recover, checkpointEvery, abortOnSaveChange}`, `pools`, `rebring`, `steps`. A step has an `id`
and exactly one of:

| Step | Fields |
| --- | --- |
| flow | `"flow": NAME` (JSON or builtin flow), `vars {}`, `instance` (role `game`) or `instances {role: name}`; per flow rules, undeclared vars are an error |
| call | `"call": {instance, command, args, timeoutMs, save}`, `expect [assertions]` (same assertions as scenarios), `allowError` |
| checkpoint | `"checkpoint": "save-integrity"`, `mode` baseline\|verify, `instance`; a failed verify aborts the session (exit 3). With `checkpointEvery` N a verify runs every N executed steps and, unless the plan ends with one, at the end |
| sleep | `"sleep": ms` |

Per step: `timeoutMs` (cancels cooperative flows, abandons others 30 s later), `retries` (default 1, after a successful recovery),
`recover` (default true), `needs [instances]`.

**Auto-recovery**, after a failed/timed-out step, per involved instance: healthy (gameplay, no transition, SSMP connected)?
nothing to do. Else `/unstick` (6 s), else `to-main-menu` and the plan's `rebring[instance]` steps (e.g. host/join again),
else the instance is **marked dead** (kept in the state file, printed) and the session continues with the others; steps that
need a dead instance are `skipped-dead`. After a successful recovery the step is retried once.

**Pools = concurrency.** Steps with `"pool": "pairs"` form a segment; the units of `pools.pairs` (`{name, vars:{hostInstance,
clientInstance}, instances}`) take steps from one shared queue and run them **concurrently**; the unit's vars are available as
`${hostInstance}`, `${clientInstance}`, `${unit}`. Consecutive steps with the same `group` stay together on one unit in order (a
step marked `always` runs even if an earlier one in the group failed, e.g. restore). A unit that dies hands its remaining work
(and the step it was on) to the other units; with no live unit left they become `skipped-dead`. Per-pair fps (from
`entity-type-check`) is in the report: compare pair A/B and a 2-instance run to see whether 4 instances overload the PC.

**Restores after a lost instance.** When a unit loses an instance mid-group, the group's remaining normal steps are not run, but its `always` (restore) steps still run on the instances of that step that are still alive (`boss-restore` with the dead `otherInstance` blanked; a dead host's restore goes to the live client; a dead `admin` falls back to the step's instance). A restore step whose own instances are all dead becomes `skipped-dead`. The session report has a section "Restores that did not happen" (and `restoreGaps` in the JSON, plus a `RESTORES NOT DONE` console line at the end) listing every `always` step of a started group that did not fully run and the instances that were NOT restored (they may still be in god mode, have a flag set or a boss killed). A restore that already ran on the live instances is run again by the unit that retries the group.

### Test tiers & speed

Routine sessions skip what already passed; a full end-to-end run stays available as the release gate.

| Tier | Runs | Typical time (2 pairs) |
| --- | --- | --- |
| `quick` | smoke: bring-up + save-integrity + join check, one `/tp` teleport check, one entity type per major mechanism (6), 2 bosses (first killer), one world-flag batch (5 flags + late joiner) | about 15 min for the three plans together (entity ~5, boss ~5, world ~5 incl. one bring-up each; a session that finds the instances already up skips the bring-up) |
| `normal` (default) | every unit never run, whose last run failed, or that is **stale** (below), plus a random 5% of the passed ones as canaries (`--canary-pct`, `--seed`) | nothing changed: about 10 min for all three; after a change to generic entity code every entity type and boss is stale (about the full time) |
| `full` | everything, no skipping (release gate; drivers run it before real play) | entity about 35 min, boss about 30 min, world about 85 min (estimates from `tiers.json` defaults; replaced by real timings from the ledger) |

```sh
harness gen-plan entity-matrix --tier normal --out ent.json      # prints: N of M units to run, estimated X min, a full run about Y min
harness session ent.json                                         # prints the estimate again, then runs
harness session ent.json --tier full                             # regenerates the plan for another tier (the plan stores its gen-plan arguments)
harness gen-plan boss-matrix --tier quick ... ; harness gen-plan world-matrix --tier normal ...
```

`--tier` works on `entity-matrix`, `boss-matrix` and `world-matrix` (`gen-plan` and `session`). Default pairs are now
`pc-a:pc-a-2,pc-a-3:pc-a-4` (slots 1-4); `--pairs` overrides. Pairs take work from **one shared queue**: whichever pair is free takes the
next batch/boss group (work stealing, no static split), longest entity batches first so the tail is short.
All instances always join ONE server (first = host, slot 1). `--instances pc-a,pc-a-2,pc-a-3` names them directly (host first; instead of `--pairs`); `world-matrix` uses the host and the client list, and the late joiner rejoins with its own bring-up slot (never the host's; `--rejoin-slot` overrides). `harness flow <non-multi flow>` without `--instance` picks the instance that hosts the server when several are connected.

**What is a unit.** `entity:<type>`, `boss:<id>/<killer>`, `world:<mode>:<flag>`, `smoke:integrity|join|teleport`. A unit result is a set of checks
(`registered hp drift anim fsm damage kill ...`).

**Results ledger** (`~/.local/state/ssmp-harness/ledger.json`; `HARNESS_LEDGER` or `--ledger FILE` override; `harness session --no-ledger` to not record).
Every session appends each unit it ran: pass/fail, per-check details, time, average duration, and provenance: SSMP repo commit (HEAD of the SSMP checkout
at the time: `--ssmp-repo`, `HARNESS_SSMP_REPO`, `SSMP_REPO`, else `/srv/workspace/repos/SSMP/SSMP`), harness (CLI) commit, plugin commit (from the plugin hello), session.
The last **pass** is kept separately (with its commits), so a later failure still knows what the last good commit was.
Infrastructure failures (dead instance, skipped steps) are not recorded as unit results.

```sh
harness ledger show                      # per kind: units, last passed/failed, never passed, total average time; the failing units
harness ledger show entity               # a kind, or a glob (boss:moorwing/*), or one unit (full JSON with checks and history)
harness ledger stale [entity]            # which passed units are stale now, and why
harness ledger reset entity:Aknid        # forget a unit (glob ok: world:world:*); --all forgets everything (then normal == full)
```

**Staleness** (`data/code-areas.json`, override in `~/.local/share/ssmp-harness/data/`): coarse and conservative. A passed unit is stale when
`git -C <SSMP repo> diff --name-only <its pass commit>..HEAD` touches a glob of its kind (entity: `SSMP/Game/Client/Entity/**`, server entity data,
entity packets, `action-registry.json`; boss: Entity/**, `Save/**`, difficulty, `save-data.json`, `entity-registry.json`; world: `Save/**` (client and server, incl. WorldMerge),
`WorldDataCommand`, `save-data.json`; smoke: client manager/save/teleport/networking), or, for an entity type, when its own entry in
`entity-registry.json` changed (the registry file alone does not stale every type). Unknown commit, no recorded commit, no SSMP repo, a kind
without a mapping: stale. Uncommitted SSMP changes are not seen (the diff is `<commit>..HEAD`). A change of the harness' own check logic is not detected:
`harness ledger reset 'entity:*'` (or run `--tier full`) after changing a check.

**Scene-batched entity checks.** `gen-plan entity-matrix` groups types by scene with a greedy set cover over the census (the scene holding the most
still-unplanned active types first; ties: fewer other active enemies, faster load; at most `entityBatch.maxTypesPerScene` = 10 per scene, rarest types first) and
emits one `entity-scene-check` step per scene (`--no-batch`: the old one `entity-type-check` step per type). In one scene load per pair: load (both
instances at the same time), god mode, unique scene host, settle; then registered/hp/drift/anim/fsm are sampled **together** for all types; then damage and
kill one type at a time (bosses are read-only and last; a spawn-parity window around each kill; one wait at the end for `entity_repeated_death`/revival).
A type that is missing on arrival, died before its turn or whose scene changed under it is re-checked alone in another scene. Per-type checks, the
`entity-checks/<type>-<ts>.json` files and the session report rows (`ent-NNN-Type`, numbered over all candidates so ids do not change with the tier) have the same shape as before.
On the real census (204 active types) the cover needs 88 scene loads instead of 204 (47 types are alone in their scenes).

**Sample windows** (`data/tiers.json` `samples`, or `--observe-ms --sample-ms --settle-ms --fsm-every --anim-window-ms --post-kill-ms --repeat-wait-ms`):

| Setting | Old | Now | Why |
| --- | --- | --- | --- |
| `observeMs` / `sampleMs` | 10000 / 1000 (10 samples) | 4000 / 500 (8 samples) | hp equality is deterministic (one mismatch fails); drift needs two consecutive samples over tolerance (0.5 s steps still catch it); anim passes at >= 20% matches, 8 samples resolve 12.5% |
| `animWindowMs` | 3 samples at 1 s | 3000 ms (6 samples at 0.5 s) | the "other side may lag by a clip" tolerance stays 3 s whatever the interval |
| `fsmEvery` | every sample | every 2nd | the check is whether the non-scene-host's Control FSM is enabled, which is constant after the clone is set up |
| `settleMs` | 3000 | 2000 | paid once per scene now, not once per type |
| `postKillMs` / `repeatWaitMs` | 3000 per type | 1500 per type / 2000 per scene | repeated death needs 10 host deaths to log; the revival check also runs at the end |

Both instances of a pair now also load the scene concurrently (also in the single-type check).

**Less idle time.** The bring-up steps (`host`, `join`) are skipped when the instance is already in gameplay with SSMP connected (and hosting, for the host): `up-... already up`;
`--no-skip-up` forces them. World batches re-join the first client (late-join check, the slowest part: main menu + join) every batch in `full`, every 3rd in `normal`, never in
`quick` (`--rejoin-every N` overrides; `tiers.json` `rejoinEvery`). The session keeps the joined session across steps; only recovery goes via the main menu.

**Reports.** The session prints the tier line at the start (units to run/skipped, estimated minutes from ledger timings, minutes a full run would take), per-type
rows under each batch step, and at the end `units: N run, P passed, F failed; tier normal: S skipped (up to date), saves about M min of about T min for a full run`
(also in `<plan>.report.md`/`.json`: `unitsSummary`, `tier`, `units`, per-step `rows`).

### Phases (what the driver agent runs)

1. **Bring-up + plan generation.** All instances connected to the **one** SSMP server (first instance hosts, others join with
   slots 1-4; slots 2-4 are copies in the multiplayer save folder):
   `harness gen-plan bringup --pairs pc-a:pc-a-2,pc-a-3:pc-a-4 --out bringup.json && harness session bringup.json`
   (options: `--slots 1,2,3,4 --usernames Host,Client,Third,Fourth --address 127.0.0.1`). All plans below start with the same
   save-integrity baseline + bring-up unless `--no-bringup`.
2. **Census** (`flows/census.json`, builtin): `harness flow census --var instances=pc-a,pc-a-2,pc-a-3,pc-a-4`. Scene list
   `sceneFile=all-scenes.txt` (default, 500 confirmed rooms from SSMP's save data; `!` excluded = menus/cutscenes/memories, `?` = unverified:
   `includeUnverified=true` to try them), `sceneFile=live` (the running game's `scenes/list`: build settings + map scenes), `scenes=A,B:gate`,
   or a file path. The instances take scenes from a shared queue, **each in its own scene at the same time**. Per scene: `scene/load`
   (gate default `left1`, the game falls back to the first gate), wait settled, every HealthManager (name/type/hp/active/dead/position/
   components/FSMs, SSMP id + type = registered, `registryType` from entity-registry.json), persistent items (`scenedata/list-candidates`,
   classified world/personal with save-field-classes.json rules + save-item-classes.csv), new warning/error log lines. Output
   `<report dir>/census/census.json` (state, resumable: re-run the same command; failed scenes are retried with `retryFailed=true`) and
   `census.md`: totals, per-type table (scenes, count, registered yes/no/partial), unregistered types ranked, scenes that failed to load.
   An instance that dies stops; its scene goes back to the queue. Needs SSMP connected, otherwise everything counts as unregistered
   (recorded as `ssmpConnected=false`, the md says "unknown").
   **Full census in one go:** with three instances connected (`pc-a`, `pc-a-2`, `pc-a-3`, games on the main menu or already in the
   session), `harness session plans/census-full.json` (next to the binary: `~/.local/share/ssmp-harness/plans/census-full.json`) runs
   save-integrity baseline, bring-up (host + 2 joins), the census over all of `scenes/all-scenes.txt` on the 3 instances at once
   (about 30 scenes per 45 s) and the integrity verify. After a crash or restart: `harness session plans/census-full.json --resume`
   (finished scenes stay in `census/census.json`; `--var`-free; failed scenes: `--resume --retry-failed`). Change instance names or
   scene file by editing the plan's `instances` / census `vars`. The census records per-scene and per-instance fps (`fpsAvg`, `fpsMin`;
   table "Performance per instance" in census.md, `perInstance` in census.json).
3. **Entity matrix.** `harness gen-plan entity-matrix --tier normal --census census.json --out ent.json` (see [Test tiers & speed](#test-tiers--speed); scene-batched, `--no-batch` for one step per type; default pairs `pc-a:pc-a-2,pc-a-3:pc-a-4`)
   (`--types A,B`, `--only-registered`, `--skip-boss`, `--observe-ms 10000`) then `harness session ent.json`. One step per ACTIVE type (inactive-only types are listed under `unplanned`), ordered by type, with one representative scene each (fewest other active enemies, fastest load; passed as `preferScene`, other census scenes are the fallback), running
   `entity-type-check` (below), pooled over the pairs, each pair in a different room (an in-process room lock prevents two pairs in the
   same room). Failures list the check: `registered`, `hp`, `drift`, `anim`, `fsm`, `damage`, `kill`, `no-repeat-death`.
4. **Boss matrix.** `data/bosses.json` (table, generated by `tools/gen_bosses.py` from PlayerData defeated*/encountered* + scene names; fields
   `id name scene gate enterX enterY defeatedFlags encounteredFlags battleSceneIds worldVariant prerequisites notes confidence bossEntityName`,
   `null` = unknown, `confidence` curated-guess/name-match/unknown; 8 of 67 have a scene so far, **fill in the rest by hand**: `boss-start`,
   `scene/map --full`, `boss-candidates`). `harness gen-plan boss-matrix [--bosses FILE] [--killers nonhost,scenehost] [--bosses-only id,id]
   --pairs ... --out boss.json`: per boss and killer a group of `boss-start` (serverReset, otherInstance = the pair's client) -> `boss-defeat-shared` -> `boss-restore`
   (always runs). Bosses without scene or defeated flag are listed under `unplanned` in the plan (and counted on stdout).
5. **World flags.** `harness gen-plan world-matrix --tier full --pairs ... --out world.json` plans EVERY synced key of SSMP's `SSMP/Resource/save-data.json`
   (`--save-data FILE`; default: the SSMP checkout): PlayerData bool/int/float (`world` and `personal` class) and persistent bool/int scene items (`items` = world
   class, `pitems` = personal class). Nothing is sampled (`--max-items` / `--max-personal` are opt-in caps; what they drop is listed). Keys that are not planned
   (Sync=false, merge=session unless `--include-session`, non-scalar types, geo rocks, list variables, bool/int twins) are listed with their reason under
   `unplanned` and in `harness coverage`. Options: `--kinds world,personal,items,pitems`, `--batch 50` (world PlayerData), `--personal-batch 200`,
   `--item-batch 150` (items are grouped by scene: whole scenes per batch, a scene is loaded at most once per batch and instance),
   `--rejoin-every 1`, `--rejoin-slot 2`, `--shard I/N` (disjoint batches, stable over tiers: split a full run over N sessions), `--resume` (skip keys that
   already passed on the current SSMP commit). Batches are `world-flag-batch`: `world` = `/worlddata set pd` to a changed value for every player -> every
   client shows it -> the first client leaves and **rejoins** (late joiner) and shows it; `personal` = changed locally on the host, the clients and the rejoiner
   keep their own value; `items` = `/worlddata set Scene "id" v` (clients: scene loaded once if SceneData has no entry yet); `pitems` = `scenedata/set` on the
   host only, clients unaffected. **Before-values of every key are journalled to disk first (`world-journal/HOST.json` in the report dir) and restored
   exactly (verified by re-reading); a journal left by a crash is restored at the start of the next batch.** Server-wide sets reach every pair: batches are
   never pooled (strictly sequential); parallelism = `--shard` over separate sessions. `harness coverage` shows keys per class (synced / planned / pass /
   fail / skip / never-run), the exclusions and the full-run estimate.

   **Flag sweep** (what the ledger still owes: failed, skipped, never run, or run under another save-data.json entry), unattended on two pairs with their own servers
   (hidden slots 5/6 and 7/8 only); make both plans, then run each:
   ```
   harness gen-plan world-matrix --scope gaps --tier full --part 1/2 --pairs pc-a-5:pc-a-6 --topology per-pair --item-batch 60 --out sweep1.json
   harness gen-plan world-matrix --scope gaps --tier full --part 2/2 --pairs pc-a-7:pc-a-8 --topology per-pair --item-batch 60 --out sweep2.json
   harness session sweep1.json        # after a stop: --resume
   ```
   Parts are split by room. An item without a SceneData entry gets it the game's way: its room is loaded and left (leaving is what writes it). One that is in the
   room but writes none is tested through the save data; one with no object in the room is skipped with verdict `not-testable` and the room's items as proof.
   Memory rooms and `scenes/unloadable-scenes.txt` are not loaded. Afterwards, to repeat everything else on the new code: the same two `gen-plan` lines with
   `--resume` instead of `--scope gaps` (and without `--item-batch`).
6. **Close.** The session ends with a save-integrity verify automatically; read `<plan>.report.md`.

Resuming after a crash/restart of the PC or the daemon: bring the instances back (`harness session bringup.json --resume`, or plain
`harness session PLAN --resume`: the `rebring` steps rejoin an instance that is at the main menu), then `harness session PLAN --resume`.

### Coverage buckets and `harness coverage`

`gen-plan entity-matrix` classifies EVERY census type into exactly one bucket, each with a reason (`unplanned` entries carry `bucket`/`reason`; the plan's `buckets` has the counts):

| bucket | meaning |
|---|---|
| `planned` | an active, alive census entity exists: normal entity check |
| `boss-matrix` | a boss of `data/bosses.json` (by `entityType`, `bossEntityName` or the boss name); covered by the boss matrix (ids listed) |
| `activation-needed` | registered, but only inactive in the census: planned in `enta-*` scene batches whose `activate` var holds recipe steps (`go/set-active` of every ancestor of the census path, `BattleScene.StartBattle` via `reflect/call`, the enemy's `BATTLE START` fsm event). Run on the scene host before sampling; a failed activation is a failing `activation` check. The steps come from census path evidence only (the census does not record which ancestor is inactive): verify live. `--no-activation` lists them as unplanned instead |
| `not-synced` | `data/not-synced-types.json` (unregistered types only) |
| `unknown` | needs investigation, evidence in the reason: pooled `(Clone)` roots with no known spawner, only in slow scenes, no entity detail, prop-like unregistered objects, and **SSMP: not registered** (unregistered real enemies: HP plus enemy effects components; SSMP decides to register them or add them to not-synced-types.json) |

`harness coverage [--census F] [--ledger F] [--summary] [--all] [--json FILE] [--ssmp COMMIT]` prints, from the census and the results ledger, the per-bucket counts with pass / fail / skip / never-run and the pass count on the latest SSMP version, one row per type (last result, SSMP version, date), the bosses by id (`boss:<id>/*` ledger units) and the world flags by class (world / personal / items).

### Save-file merge check (`save-merge`, `save-restore`)

`world-flag-batch` with a rejoin also verifies the own-save merge ON DISK (design `own-saves-world-sync.md` 4.1). Sequence: `save/read` of the late joiner's slot at the batch start (`file0`); batch changes; the joiner leaves (normal game save through `to-main-menu`) and its file is read (`own`); it rejoins (live = host world); it saves again (`to-main-menu`) and the file is read; it rejoins; the journal restore runs as before (live values exact); it saves once more and the file is read again; it rejoins (stays connected for the next batch). The slot is `rejoinSlot` (default 2) of the multiplayer save folder; `adoptStory=true` when the joiner runs with Adopt host's story progress.

Per key, `save-merge` expects (`SavedExpectation`): `or`/`union` = own OR server (numbers: max), `max` = max(own, server), `session` = the session (server) value, `bundle` = own (own OR server with `adoptStory`), scene item bool = own OR server, scene item int = max, personal flag / personal item = the joiner's live value. Rules without a defined value (`setonce`, unknown) and keys absent from the file are `skipped`. `save-restore` expects the same merge applied to the restored live value, with the file after the late-join save as `own`; the or/max/session merges cannot lower a value on disk, so the joiner's slot file keeps the session's progress: the batch adds a NOTE issue listing keys whose file value differs from the batch start, and the slot should be recopied from its backup before it is used as a pristine save. Results: unit checks `save-merge` / `save-restore`, metrics `saveMergeOk` / `saveMergeBad` / `saveRestoreBad` and the file hashes. `harness coverage` shows `save-read N ok / M fail` per world class (units whose last run verified the file). `saveMerge=false` turns it all off (one rejoin instead of three).

### `entity-type-check`, `census`, `world-flag-batch` flows

`harness flow entity-type-check --var type=Mossgrub [--var hostInstance --var clientInstance --var census=FILE | --var scene=Bone_04]`:
host + client in a census scene with that type (few other entities, registered first), god mode, unique scene host, then for `observeMs`
(10 s) every `sampleMs`: registered on both (same ssmpId), hp equal, position drift (> 1.5 units twice in a row), `anim` (tk2d clip, new in
`entities details`) and Control FSM state agree (fails only if they almost never match), client hit by 1 reflected on the host, client kill -> dead
on both, 3 s later no `entity_repeated_death` and no revival; restores SceneData the kill changed. Bosses get read-only checks only
(`allowBoss=true` to hit). Writes `<report dir>/entity-checks/<type>-<ts>.json`. New plugin command `scenes/list`
(needs the plugin built from this repo; `sceneFile=all-scenes.txt` works without it).

**`fsm` and `anim` checks (changed after live session 14).** SSMP keeps TWO objects per entity (`Entity.cs`: `Object.Host` = the original, `Object.Client` =
a clone). Only the scene host runs the original's PlayMaker FSMs; on every other player the original is inactive and the clone is shown with
`fsm.enabled = false` (`ProcessClientFsm`), driven by synced action/animation/position packets. So comparing the Control FSM's active state between
two players is invalid by design (0/9 matches for ~130 types). `fsm` now only fails if the NON-scene-host's Control FSM is enabled (running) in most
samples (double simulation); the state equality is printed as information. `anim` (SSMP forwards `tk2dSpriteAnimator.Play`) is kept and compares the
LIVE (active) object of each instance (the entities list holds both objects; the old code could pick the inactive original) with a 3-sample window.
Re-check a few types after this change before reading anim failures as bugs.

**Census file resolution.** Every census reader (`entity-type-check`, `gen-plan`, `summoner-table`, `scenes-gen`, spawn parity) uses
`CensusLocator`: `--census`/`census=` (file or dir) > `HARNESS_CENSUS` > the newest of `<report dir>/census*/census.json` and the path in
`<report dir>/census-latest.txt` (written by every census run). **Scene files**: `scenes-gen` writes to the generated dir (`HARNESS_SCENES_DIR`, else
`~/.local/share/ssmp-harness/scenes`), which is searched first per file, then the shipped `scenes/` (next to the flows/binary, `./scenes`).
**Slow scenes**: `scenes/slow-scenes.txt` (25 scenes that timed out at 60 s in census2 + `Last_Dive`, `Last_Dive_Return`, `Bay_Treasure_Island` that left
instances in `EXITING_LEVEL`) are skipped by census scene lists, entity-type-check candidates and `gen-plan` unless `includeSlow=true` / `--include-slow`;
when included they get `slowSceneWatchdogMs` (180000). Census rows carry `reason` (`timeout`, `scene-not-found`, `main-menu`, `hang: ...`, `error`).
**Save integrity in plans** uses `mode=ensure`: verify against the existing baseline, create one (loudly) only if none exists; `gen-plan --reset-baseline`
re-takes it on purpose.

### Regenerating the data files

```sh
dotnet run --project tools/DllScan -- /srv/workspace/repos/SSMP/game-ref/Managed/Assembly-CSharp.dll strings '^[A-Z][A-Za-z]*(_[A-Za-z]+)?_[0-9]+[a-z]?(_[A-Za-z0-9]+)*$' > dll-strings.txt
python3 tools/gen_scenes.py ../SSMP/docs/design/save-item-classes.csv dll-strings.txt scenes/all-scenes.txt
python3 tools/gen_bosses.py ../SSMP/docs/design/save-field-classes.json ../SSMP/docs/design/save-item-classes.csv scenes/all-scenes.txt data/bosses.json   # overwrites hand edits!
```
The game DLL is only read, never committed. `harness selftest` runs all of the above against a simulated game.

### Driving without screenshots

`scene/map` describes the scene around the hero from game data, and `hero/goto` walks there with injected input.
Together they let an agent navigate from text, without images.

```sh
harness map pc-a                              # ASCII grid around the hero + gate list (cheapest to read)
harness map pc-a --cell 0.5 --width 120 --height 50
harness map pc-a --json --radius 25           # compact geometry (boxes/polylines), hazards, gates, ...
harness call pc-a hero/goto '{"dx": 20}'      # walk 20 units right (x for absolute, y optional)
harness call pc-a hero/goto '{"gate": "right1"}' --timeout 60000   # leave through a gate, wait for the new scene
harness flow goto-gate --var gate=left1
harness run scenarios/nav-smoke.json --instance game=pc-a
```

Grid (`format: "grid"`, default `cell=1` unit, `width=40` x `height=20` cells centred on the hero, max 160x80;
`rle: true` / `harness map --rle` writes runs of 4+ equal symbols as `X{n}`, e.g. `.{37}#{3}`);
row 0 is the top, `origin.left/top` give the world position of the top-left corner:

```
........................................
.....######.............................
D.........H..........E..........^^^...D.
########################=====###########
```

| Symbol | Meaning | Source in the game |
| --- | --- | --- |
| `#` | solid terrain | non-trigger colliders on the hero's ground layers, mask `0x2100` = layers 8 (`TERRAIN`) and 13 (what `HeroController` uses for ground checks); one `Physics2D.OverlapBox` per cell |
| `=` | one-way platform | collider used by a `PlatformEffector2D` with `useOneWay` |
| `^` | hazard | `DamageHero` with `hazardType` not `NON_HAZARD`/`ENEMY` (SPIKES, ACID, LAVA, PIT, COAL, ZAP, SINK, STEAM, RESPAWN_PIT, ...) |
| `D` | transition | `TransitionPoint` collider (gate names: `left1`, `right1`, `top1`, `bot1`, `door...`) |
| `B` | bench | `RestBench`, `BellBench` |
| `I` | interactable | `NPCControlBase` and other `InteractableBase`, `Lever`, `BridgeLever`, `Breakable` |
| `E` | enemy | alive, active `HealthManager` (collider bounds) |
| `P` | other player | SSMP remote players in the local scene |
| `H` | hero | hero collider bounds |

The grid result also lists the gates (`transitions`: name, side, bounds, `targetScene`, `targetGate`, `door`).
JSON (`format: "json"`, `radius=30` around the hero or `around: [x, y]`, `include` to pick parts): `scene`,
`bounds` (`GameManager.sceneWidth/Height`, origin 0,0), `hero` (`pos`, `vel`, `box`, `facing`, `state` flags:
onGround, jumping, falling, dashing, touchingWall, wallSliding, wallClinging, swimming, transitioning, atBench,
noInput, ...), `terrain` (`{x,y,w,h}` boxes; `{poly:[[x,y],...]}` / `{line:[...]}` simplified with
Douglas-Peucker at `simplify=0.25`; `oneWay`), `hazards`, `transitions`, `interactables`, `enemies` (bounds, hp,
`ssmpId`), `players`. Coordinates are world units (the hero is about 1 unit wide and 2.5 tall).

`hero/goto` is a greedy controller, not a path finder. It holds Left/Right toward the target and makes full-height
jumps when:

* a solid wall is right ahead (within 0.5 units, so the whole rise happens at the wall),
* there is no ground ahead and the target is further on,
* the target is above and close,
* or progress stalls.

Jump height comes from the hero's own fields (decompiled `HeroController.Jump`/`FixedUpdate`): while Jump is held,
each FixedUpdate sets velocity.y = `JUMP_SPEED` for `JUMP_STEPS`+1 steps, then the hero rises ballistically under
|`Physics2D.gravity.y`| × `DEFAULT_GRAVITY`; releasing Jump early (after `JUMP_STEPS_MIN`) halves the upward speed.
So Jump is held until the computed apex (`(JUMP_STEPS+1)·dt + JUMP_SPEED/g`, plus 50 ms), and the max height is
`JUMP_SPEED·(JUMP_STEPS+1)·dt + JUMP_SPEED²/(2g)` (`Shared/JumpPhysics.cs`). The values are read at runtime (they
are prefab data, not in the DLL) and returned as `physics` (`maxJumpHeight`, `jumpHoldSeconds`, `jumpSpeed`,
`jumpSteps`, `gravity`, `hasWalljump`, `hasDoubleJump`). 
Walls/ledges: a solid wall within 3 units ahead (measured in 0.25-unit steps above the feet) that a jump can clear
(max jump + double-jump gain) is handed to the climb planner (`Shared/ClimbPlanner.cs`). Running into the wall
first makes the hero touch/cling to it, and Jump then is a wall jump *away* from it, which is what failed in game.
So the planner:

1. **run-up jump**: stands off at the distance covered while rising to the ledge (`RUN_SPEED` × time to height,
   from the jump physics), backing off if closer; runs toward the wall, jumps with Jump held to the apex and the
   direction held; **double jump** near the apex if still below the ledge (`hasDoubleJump`);
2. **wall jump**: if it ends up on the wall anyway: releases the direction, presses Jump (wall jump off), holds
   toward the wall again after the wall-jump lock and double jumps (a wall jump restores it); on the wall again it
   chains wall jumps.

Landing below the ledge is a failed attempt; after 3 it gives up (`stuck ...; climb: 3 climb attempts failed
(last: ...)`). The result's `climbs` lists each wall: `result` (`cleared`/`gave up`), `strategy` that cleared it
(`run-up jump`, `run-up jump + double jump`, `wall jump + double jump`, `chained wall jumps`), `attempts`,
`wallJumps`, `reach`, `log`. `harness selftest` runs the planner against a small simulation with the session-3
numbers (3 and 4.5-unit ledges from a run, standing against the wall, the cling case, no abilities, too high).

`stuckAction` (default `drop`): when the walk fails, all injected input is released and the call waits (max ~3 s)
until the hero stands on the ground, pushing away from a wall it still hangs on; `settled` in the result/details
says how it ended. `stuckAction: "none"` returns at once.

It stops once x is within `tolerance` (default 0.5), mid-air included, unless `y` is given (then also within
max(tolerance, 1.5) of y and on the ground). Progress means the remaining distance shrank by 0.3; without progress it
jumps (when on the ground, up to two times), and gives up with `stuck` after 3 s once the jumps are used, or after
5 s in any case (e.g. clinging to a wall or wedged mid-air, where the old version ran into the timeout). The reason
comes from terrain probes, e.g. `stuck: no progress for 5.0s; blocked by a wall at x≈21 higher than a jump; on a
lower level than the start (y 18.9 vs 22.6); hanging on a wall`; with the jump physics known it adds e.g.
`(max jump ≈ 4.6 units: should be jumpable (take-off/ledge problem?))` or `too high for a single jump`, and
`no wall jump ability` / `2 wall jump(s) tried`; `timeout` messages carry the same hint. The
error's `details` carry start/final position and jumps. With `failIfNotReached=false` it returns `reached:false`.
The progress rules live in `Shared/GotoProgress.cs`; `harness selftest` replays the in-game failure trace.

`{gate}` walks 3 units past a left/right gate, onto the centre of a bottom gate, presses Up at a door, or jumps
under a top gate. It then waits until the new scene is entered.

It does not: plan routes, use dashes or the harpoon, avoid hazards or enemies, or know
about moving platforms. Check the map first and use intermediate `x` targets.

### Local API (`/api`, loopback only)

| Method / path | Body / query | Result |
| --- | --- | --- |
| `GET /api/health` | | `{ok, version, instances, lastEventSeq}` |
| `GET /api/instances` | | `{instances:[{instance, session, processId, connectedAt, lastSeen, polling, inFlight, hello}]}` |
| `POST /api/instances/{name}/call` | `{command, args, timeoutMs}` | `{ok, result \| error:{code,message}, durationMs, roundTripMs, instance}` |
| `GET /api/events` | `since, limit, source, kind` | `{events, lastSeq, latestSeq}` |
| `GET /api/ssmp-server/status`, `POST .../start \| stop \| input` | start: `{path, port, fullSync, copy, pty, waitReady}`; input: `{line}` | process status |

## AI companion (play with a bot instead of a second person)

One game instance can play a second player for you: it walks after you, jumps and drops where you did, waits and strolls about
while you stand still, and attacks the enemies and bosses it meets with real nail swings, so SSMP's normal sync is exercised. You
play the host by hand; the companion is a normal SSMP client with its own multiplayer save. It is separate from the automated test
sessions and never touches single-player saves (it refuses to start unless the multiplayer save folder is active).

**Start it** (on the instance that should be the bot; both players must be in the same SSMP session):

```
harness companion pc-a start                       # follows the only other player
harness companion pc-a start --player Alice --aggressiveness high --invulnerable
harness companion pc-a status                      # state, target, counters
harness companion pc-a stop
```

Or set a hotkey in `BepInEx/config/ssmp-test-harness.cfg` (section `[Companion]`, `ToggleKey`, off by default) to toggle it from the
bot's own window. The other options live there too (`Player`, `Aggressiveness`, `Teleport`, `Invulnerable`, `Wander`,
`WanderRadius`, `Leash`). The bot's overlay shows its state, e.g. `Companion: Wander (host idle)  hits 12/3  deaths 0  tp 1`.

What it does:

* **Locked by the game**: after a death in the tutorial (and at the start of a new game) the game holds the hero until Bind is pressed (respawn marker with a custom wake-up; inferred, the script is not in the decompile). When the hero stays locked for 2 to 4 s, has less than full health and enough silk, and nothing to interact with is near, the companion holds Bind for 1.5 s (state `AwaitInput`, up to 6 tries). It never presses Submit or Jump, so no dialog, shop or menu is confirmed. A bench is left after a short pause. `status` shows `awaitPresses`, `lockedSeconds`, `gameState` and `fader` (screen fader alpha, HUD, main camera); a fader left black while playing is faded in again (event `companion.black_screen`).
* **Gates**: after a `/tp` it may stand inside the trigger of the gate the host just came through, which would take it back to the previous room; it then blocks gate transitions in its own game for a moment and walks out of the zone (event `companion.gate_guard`). When the host leaves through a gate it follows the host's recorded route to where the host vanished, then walks through (a scene load via the gate is the fallback after 18 s).
* **Travelling**: when you really move away it follows (small movements do nothing) and stops a few units short of you, not on top of you.
  It records your path and jumps where you jumped (height and hold time from your jump), drops where you dropped, and skips loops.
  On open ground it simply walks to you. Sprints with the dash when far behind.
* **Standing around**: when you idle it strolls to random safe spots within `WanderRadius` of you, pauses, turns around, sometimes hops
  onto a nearby ledge. No hazards, no exits, no benches, NPCs or shops.
* **Fighting**: attacks living enemies that SSMP syncs, near you or near itself, on the side of the enemy you are not on, swinging
  up and down when it makes sense, stepping back after hits, healing when it is safe, dodging close attacks. It breaks off if you travel on or
  it ends up too far from you for a few seconds (`Leash`). Against a boss the arena is the limit, not your distance.
* **Rooms**: when you leave through a gate it takes the same gate; if the gate is unknown or walking fails it uses a scene load with that gate or
  `/tp <you>` (only if `Teleport` is on). It never loads a scene you are not in.
* **Dying**: it respawns normally, then comes back to you. `--invulnerable` turns on god mode for it instead.
* **Safety net** (`Teleport`, default on, logged and counted): if it is stuck, a trail segment fails twice (for example a jump needing an ability its
  save lacks) or it is far away for many seconds, it teleports next to you on safe floor.

You can use the bot's window normally; keyboard input there is not blocked, so leave it alone while it runs or press `companion stop`.

Events for other tools (kind `state`, rate limited): `companion.started`, `companion.state` (from, to, reason), `companion.stats` (every
10 s: hitsTaken, hitsDealt, swings, deaths, teleports, trailTeleports, stuckRecoveries, exitsTaken, weakSpots), `companion.teleport`,
`companion.weak_spot` (scene, x, y, reason: where a recorded route failed), `companion.exit`, `companion.stopped`.

Known limits: no path finding (it follows your trail or walks straight), so vertical rooms, moving platforms, and anything you did with
abilities it lacks fall back to the teleport. It only fights enemies SSMP syncs. Hazards are only avoided by staying off them while
strolling and by dodging attacks; it does not read boss patterns.
## Watching a live session (`harness watch-sync`)

It also compares the arenas of both games (`arena/state`: doors, battle progress, camera locks, corpses and the animation they play); only differences that last over 5 s are reported (kind `arena`). Doors count while neither hero is known to be outside the arena, or once the battle is completed. `boss-start` (3 s after the start) and `boss-defeat-shared` (15 s after the defeat) do the same comparison in the `arenaCompare` step: `WARNING` lines, `warnings` in the step result and issues in the report, never a failure (`arenaCheck=false` skips it).

For when you just want to play. You host (or play next to an AI companion or a second client) and the harness quietly checks in the background that both games show the same thing. Nothing is changed in either game: it only asks for information the plugin already offers.

Start it in a second terminal (the daemon must be running, as for every other command), then play:

```
harness watch-sync --host pc-a --client pc-a-2
```

Stop it with Ctrl+C (or start it with `--for 2h`). It prints a short line only when something stays different for long enough to matter, and a small "ok" line every 5 minutes. When you stop it you get a plain-language summary, also saved as files in a new `watch-<time>` folder under the usual reports folder (`~/.local/state/ssmp-harness/reports`):

- `summary.md` / `summary.json`: what was compared and for how long, what differed, where and when, grouped per enemy type and scene with a count. Problems are split in **certain** (lasted well beyond network delay) and **worth a look** (lasted, but may be harmless).
- `watch.jsonl`: every finding and state change with its time, one JSON object per line.
- `marks/`: one file per marker (below).

If something looks wrong while you play, say so without leaving the game:

```
harness watch-mark "the boss froze for a second"
```

The watch saves the state of both games around that moment (the last polls, a fresh list of every enemy on both sides, open differences, the latest events, and the poll right after) in `marks/` and lists the note in the summary. Bind it to a shell alias or a key if you like.

What it checks, only while both players are in the same scene, not in a transition, not paused (and a few seconds after entering a scene, so late joins and scene loads do not cause false alarms):

- enemies: there on one side only, dead on one side only, hp, position (with allowance for network delay and movement);
- world flags (PlayerData of the world class, and the world scene items of the current scene); collectibles, abilities, quests and the map are personal by design and are never compared;
- from the event log: effects the scene host sent that the other player never replayed, camera shakes, boss titles and boss rewards that exist on one side only, errors/exceptions in the logs, disconnects, repaired states (`entity_client_body_kinematic`, `client_nail_immunity`... listed as information only);
- frame rate drops and signs of a hang (a game that answers slowly or not at all).

It copes with a client that restarts or leaves (it waits and starts comparing again), a scene change, a pause, and a plugin that lacks a command (that check is skipped and listed as "NOT CHECKED").

Useful options: `--poll-sec 5` (how often to look), `--flag-poll-sec 30` (world flags), `--max-duty 1` (the watch slows itself down so that its calls take at most this percent of the time), `--no-world`, `--no-events`, `--with-dead` (also ask for the list of dead enemies: more precise "died on one side" wording, but a heavier call), `--fps-low 20`, `--quiet`, `--verbose` (also print "cleared after..." lines).

Expected false alarms (all listed at the end of every summary): fast or flying enemies far from a player, hp that is exactly 2x or 4x apart (black thread / health scaling), shakes from one player's own hits, a background client that the system throttles, scene items that only update when a scene is left. Lines with "worth a look" are the ones to judge yourself; "certain" lines have persisted for at least 12 to 120 seconds depending on the kind.

Cost: every poll sends one `status` call per game (a few ms), an `entities` list per game while both are comparable, and about every 30 s one `playerdata/get` (about 350 shared keys) per game and, in a scene with shared items, one `scenedata/get`. Events come from the daemon's store and cost the games nothing. The summary reports the measured round trip of every command and the share of time they took.

## Visual sync check (`harness visual-check`)

Compares by calculation what the two games of a pair draw. **Informational only, not yet proven in a game:** it does not fail tests or notify anyone, and the exit code does not depend on findings (2 = could not record).

```
harness visual-check --host pc-a --client pc-a-2 --for 60s              # record, compare, report
harness visual-check --host pc-a --client pc-a-2 --for 10m --record-only --out DIR
harness visual-check --replay DIR                                       # compare a recording again, no games
```

Each game keeps samples (2 per second, wall clock time): camera, heroes, fade, the list of visible renderers (players, HUD and name tags left out; the client's `Name(Clone)` copy and the host's original get one key) and a 320x180 picture without HUD and overlay. Samples at most 0.3 s apart are paired. A pair is compared only with the same scene, both in play with hero control, no fade or transition. The list is compared for what is inside both views; pictures only when both cameras are (nearly) at the same place, with the tiles around heroes left out.

A difference is reported only if it lasts (`--duration`, default 1.5 s; particles 3 s). Kinds: `missing` (on the host, not on the client), `extra`, `elsewhere`, `z`, `alpha`, `flip`, `scale`, `frozen` (animation runs on one side only), `sprite` (different still picture), `particles-missing`/`particles-extra`, `tiles` (picture). Two levels, in separate tables. **Gameplay** (what can be fought, hit by, stood on or used; also everything of unknown level) gets all rules. **Scenery** is reported only when missing, extra, more than 2 units elsewhere, at another depth, or standing still for at least 5 s. At both levels a slow object more than 0.5 higher or lower is `elsewhere` (water height). The plugin marks each object (gameplay: synced entity, or it, an ancestor or a part of the same prefab has a health manager, hero damage, solid terrain collider, gate, lever, breakable or a non-NPC interactable; else scenery; cached per scene). In older recordings only synced entities are known and everything is listed as gameplay. The height limit applies to things that change height or exist once.

**Room settings** (kind `setting`): each sample also holds what the object list cannot show: the darkness level and hero vignette, ambient and hero light, the scene's saturation, default light and darkness, colour correction (saturation and curves), the blur plane and camera blur, the camera effects switched on, things drawn in front of the camera, and the screen fade. They are compared while the local heroes and cameras are within 4 units of each other (a hero in a darkness region really does see another room); a fade must last 5 s. Left out as the player's own: status vignettes (health, frost, maggots), brightness/contrast, blur quality.

**Picture differences are explained**: a differing tile on which a differing object is drawn (from its recorded size), or any tile while a setting differs, is listed under that finding. What nothing explains is `unexplained` and sorted first: a fault the data does not see yet. A large object or a single differing setting can claim tiles it did not cause.

**Three games** (`--client2 INSTANCE`; `--replay` of a folder with `client2.jsonl`): the pair rules run on host/client 1, host/client 2 and client 1/client 2, and the same difference (kind of difference, object, place, time) is judged by the three. Verdicts, high priority first: `client 1 is off` / `client 2 is off` (the other two agree); `only the host has it` / `lacks it` / `differs` (the clients agree: sent wrongly or never sent). `different in every game` is chance: its own section, one line per object, not counted. Normal priority: `only two could judge` (the third was not there, had not joined yet or did not look: the pair finding stands), `not confirmed` (the third matches both). Personal and own-hero things stay out as in pairs. Pictures show host, client 1, client 2 side by side, labelled (each 320x180, starting at x 0, 324, 648 and y 12; boxes in `summary.json` are relative to each game's own picture). A third game that does not record, or an empty recording, leaves a pair with `TWO GAMES ONLY`. Two games work as before. Limits: a random choice between two looks often falls the same in two games and reads as "the third is off": record twice, a verdict that changes games is chance. Objects grouped into one line are judged as one.

The report opens with one number, **findings that need a look**: one-game verdicts of high priority (`needsLook` in summary.json; each finding also has a `section`: `look`, `other`, `low`, `not confirmed`). Listed but not counted: verdicts of two games only; a picture-only verdict whose two pairs do not differ together for 3 s (it can miss a short visual fault that no object shows). Low: ambient scenery particles, that is scenery there in one game and not another whose like switches on and off in at least two games, unless it lasts 80% of the time its place was in view (it can miss scenery that blinks by itself and is wrong in one game). `not confirmed` differences are only counted at the end of the report and listed in summary.json. Three or more lines of scenery that one and the same game has or lacks from the first 15 s for half a minute or more are one line, not counted but named at the top: a personal quest or another save shows like that (so would a room state that is not synced: check it once).

Findings are listed most important first. The weight is 1 within 3 units of a hero or synced entity and falls smoothly to 0.3 at 12 units.

`--importance` (**off by default**) also applies that weight to the picture: a tile counts if difference x weight is above the limit, unless a quarter of the picture differs. It masks only the hero itself and compares the ring around it with a tolerance for small shifts. Measured on three recordings it removed no false report, lost 4 of 6 made-up faint or medium faults away from the heroes and gained one next to them.

`data/visual-accepted.json` lists differences that were decided to be fine (scene or `*`, object path with `*`, kinds, reason, who, date). They move to "Ignored" with the reason. An entry covers only the named kinds on the named object. `--accepted FILE` uses another list.

Short effects (`one-sided`): an object name (last two names) that shows in at least 3 separate episodes (more than 1.5 s apart) on one side and never on the other, one finding per parent. Sprites and particles; every sample in play counts, compared or not. An episode counts only while the other game was in the same scene, looked at that place and had nothing of that name within 2 units. Misses: an effect the other side showed even once, one that happened fewer than 3 times, and the same name playing elsewhere nearby. What is one-sided below a one-sided object (not a synced entity) is listed as that finding's part.

Appearances at another time or place (`out-of-step`; `--no-timing` turns it off): short sprites that show on both sides, matched by place first and then nearest in time (at most 3 s apart); reported per owner when at least 3 and a third of a kind's appearances are off by more than 0.6 s or 1.5 units or have no partner. Start times are halfway between samples, finer where both fall through a common height; at 2 Hz about +-0.5 s. Clocks are one PC's.
A thing caught in a single sample never counts as missing or at another place (it lives shorter than about two sampling gaps), only as late or early at the same place; `one-sided` needs 3 episodes each seen in two samples in a row. Only what really appears counts: it came and went in view (not scrolled in), both games had been in the room for 3 s, and the other side does not have it standing there all along. Left out: scenery (without roles: whatever never moves or animates and is no entity part), the players' own hit effects (by name), light and haze parts, entity bodies (the pairs follow them), things flickering at one place, and swarms (more than 6 of a kind at once). Misses: timing of anything in those groups.

How long things last (`lasts`; activation logs only, so effects, sprites and particles, not sounds): things of one kind that start within 0.6 s and 1.5 units of each other are compared by the time they stay on. Reported when one game keeps them on more than 1.5 s and twice as long at least twice, or once when it had still not ended 10 s or more later. With three games the vote decides (both clients against the host, or one client against the others); with two it is only a **hint**, listed apart and not counted. Unknown and left out: what either camera did not have in view all along, several of a kind starting together, and what the end of the watching cuts off before it is clearly the longer one. Both ends are only as exact as the log's looks.

**Activation log** (on by default, `--no-log` turns it off, also for `--replay`): while a recording runs each game notes every short effect and attack object switched on and off, on or off camera: name, start time and place, end time and place, its own hero's place at the end. Watched are particle systems (not looping ambience) and renderers that were off, belong to a spawned copy, or are fought, hit by, stood on or used. Nothing is added to game objects. Looked at every frame: what is off on an active object, what is running, and each switched off object tree once (not every renderer in it). Idle pooled objects are not looked at; the pool's `Spawn` (patched only while recording) reports them. What has been on since the room loaded is looked at slowly. When both recordings have a log (`host.events.jsonl`, `client.events.jsonl`), `out-of-step` and `one-sided` use it instead of the samples, else the old way. `out-of-step` then pairs whole objects first (a pooled spawn, a rock with its dust, a bursting pod: found by any part) and compares parts only within a pair; things that fall straight down have only x as their place; parts lacking on one object of a pair in both directions are a varying look, not a difference; a fifth of a kind off is enough. Added with it: `aims-own` ("aims at own player"): at least 3 things of a kind start at one place in both games and each ends at that game's own hero. The object pool (`GlobalPool`, `DontDestroyOnLoad`) and everything above it are no part of a name, also for older recordings. A part whose object found no partner takes one of its own kind at the same place within 0.6 s.

Timing error: each event carries `late` (time since the last look; its true start is at most that much earlier); two starts count as off only if they are off for every true time in those ranges, and a thing shorter than the other log's looks were apart then is not called missing. Both are counted (`couldNotJudge`). Times are the PC's clock at the end of a frame, plus the real network delay; the clocks are measured at the start (`meta.json` `clocks`) and corrected only when they differ by more than 100 ms. Not seen: fading by alpha, scenery switched on again, copies made under an existing object outside the pool between two samples.

Cost: the printed `recording cost` of each side. Log: `activationMsMean` / `activationMsMax` (per frame, budget 0.4 ms), `activationStartMsMax`, `activationList` (renderers, and how they are looked at), `activationPassesPerSec`, `activationAgeMsMean` / `Max` (time between looks), `activationDropped` (over 50000: that log is left out). Sampler: a sample is spread over several frames (`sampleStepMsMax`, `sampleFramesMax`, `samplesOver4ms`; each item's `dt` says how much later it was read) and packed on another thread. `longFrames` lists every frame over 60 ms with time, collections in it or in the frame before (a collection is counted one frame before its length shows) and what the recorder did; `heapMbStart`, `heapMb`, `recorderAllocMb`. The game collects garbage only when its heap is large or a room loads, so a recording forces one collection as it starts.

**Cameras apart** (heroes far from each other): a recording holds only what its camera saw. `missing` / `extra`, `one-sided` and `out-of-step` judge a spot only while both cameras had it in view; a partner at another place counts only if both places were in both views (several objects of a name: else only the one both saw is reported as missing). Appearances that could not be judged are counted, and the last line says `CAMERAS APART` (under half of the picture shared) or `TOO LITTLE OVERLAP`. Objects nobody can see (alpha 0) are not `elsewhere`, and scenery switched on during the recording that no longer changes (finished effects of pooled objects) is not compared.

A hero who only has no input (scripted tests), swims or sits on a bench is compared; a cutscene, dialogue or death (`held`) is not. Recordings without `held`: compared when the recording was at least 90% in play, the side's hero had no control for at least half of that and both camera zooms agree (counted as `comparedWithoutInput`).

When fewer than half of the pairs were compared, or no picture was, the summary starts with `INCOMPLETE` / `PICTURES NOT COMPARED` with the reason, and so does the last output line.

Rules against false reports (and what they can miss):

- The same thing under different parents: when a name only one game has is the end of a path only the other has, and 80% of the sightings meet within 5 units and 1.2 s, the longer name is cut to the shorter one. Misses: a thing under the wrong parent at the right place.
- Latency (0.4 s): a picture tile is equal if the first game's picture up to 0.4 s earlier, or the second's up to 0.4 s later, matches; an object is not `elsewhere` if it is where the first game's object was up to 0.4 s earlier (straight between samples). Misses: a real difference that happens to match an earlier moment, and delays up to 0.4 s.
- Objects that change by themselves: `scale`, `flip` and `alpha` are noise when both sides' values wander and each one's value of the moment is within the other's range; `elsewhere` additionally needs the difference to be no larger than the object's own step between samples (so a slow sea out of step is still found). Never for synced entities or objects marked gameplay. Misses: two of such objects that are really out of step, and facing of anything that turns on both sides.
- Repeats join into one line per object (or group) and kind, with the number of times and total seconds.
- `frozen`: one side must hold a picture longer than twice the longest rest of the same object on the running side (at least 1 s), while that side changes at least twice. Shorter stops are missed, and one long rest on the running side raises the limit for the whole recording.
- `tiles`: on a tile that changes by itself (water), the pair must differ more than that movement, or the 10 s averages must differ. Faint or short changes there are missed, as is stopped water of the same average brightness.
- Cameras apart: an object offset by exactly the camera offset counts as following the camera. That also hides something that wrongly follows each game's own hero. Everything under `_GameCameras` is left out of the object list.
- Differences of one kind under one parent, close together and starting and ending together, are one line naming all of them. The column "whole recording" marks what lasted from the first to the last compared pair (often personal state, but also a fault that was there all along).

`--baseline DIR` takes a recording of the same rooms at rest: what it also has is listed under "Ignored" in the report, not hidden.

The run folder (`visual-<time>` under the reports folder, or `--out`) holds `host.jsonl`, `client.jsonl` (about 100-200 KB per sample with picture; `--no-image` for lists only), `summary.md`, `summary.json` and `pairs/*.png` (host left, client right) for reported differences; `summary.json` gives each finding's `box`: per side the rectangle [x0, y0, x1, y1] in that side's 320x180 picture (the client's starts at x 324 in the file), `drawn: false` where the object is absent there. `--hz` below 2 leaves many samples unpaired.

Plugin commands: `visual/record` (`action=start|stop|status`, `hz=2`, `seconds=60`, `image`, `list`, `maxMinutes=30`; status reports the cost per sample and per frame), `visual/read` (`since`, `limit=4`), and the experimental `visual/view` (`x`, `y`, `zoom`, refused without `experimental=true`; not used by the check).

Recording cost: no sample should take over 8 ms. What costs much only once (textures, settings, names and levels of the room's objects) is done over several frames before the first sample and again after a room change, and is reported apart: `startMsMax`. `visual-check` prints each side's figures when it stops (also `visual/record action=status`): `sampleMsMean`/`Max`, `samplesOver8ms` and how many of those had a garbage collection, `readbackMsMax`, `readMsMax` (packing one sample for `visual/read`), and whole frames of the game `gameFrameMsMaxStart` (first 3 s) and `gameFrameMsMax`.

## Screen clips (`harness clip`)

A short GIF of what is **really on screen**, with fades, camera shake and the UI (unlike `visual/record`, which renders the camera only, 320x180).

```
harness clip pc-a pc-a-2 --for 15s --out both.gif
harness clip pc-a --until-event downed --pre 3s --for 8s --frames clip-down --out down.gif
harness clip --from-frames clip-down --cut 1.5s..6s --out short.gif
```

* Without `--until-event`, `--for` (default 10 s) is the length. With it, the command waits (`--timeout`, default 120 s) for an event of that name or kind from one of the instances, then keeps `--pre` (3 s) before it and `--for` (5 s) after it. At most 57 s per clip. If the event does not come, the last seconds are written and the exit code is 1.
* Two instances are put side by side with their names, on one time line (the picture times of the games, one PC clock).
* `--hz 15` (1..30), `--width 480` (64..960, per game), `--max-mb 8`: a GIF over the limit is encoded again with fewer colors and, last, every other picture.
* `--flip` turns the game pictures upside down (the caption row stays), when recording and with `--from-frames`. Needed with the first `screen/record` plugin (kit 72), which delivers them upside down.
* `--frames DIR` also keeps the single pictures (PNG + `frames.json`); `--from-frames DIR --cut A..B` (seconds from the first one, either end optional) writes a new GIF from them without a game.
* The GIF writer is our own (no ffmpeg needed): a palette per scene (a fade gets its own shades), light ordered dithering, only the changed part of each picture, real frame times.

Plugin: `screen/record` (`action=start|stop|status`, `hz=15`, `seconds=20` after which it stops by itself, `keep` = only the newest seconds are kept, up to 60, `width=480`, `hideOverlay=true`) and `screen/read` (`since`, `limit=30`). Pictures are taken at the end of a frame, scaled on the GPU, read back asynchronously where the GPU can, compressed on a worker thread and held in memory (at most 192 MB, lossless RGB, no JPG). Paused games (timescale 0) are recorded too; a window that is not drawn (minimized) gives no pictures. Both commands only read and are allowed in every state, like `screenshot`. `status` reports `skipped` (pictures left out because earlier ones were still on their way) and `errors`. Which way up the GPU delivers the rows is measured at the start of each recording: a magenta block is drawn at the top left of the screen for a few frames (not kept) and followed through the same capture, scaling and readback. `status` and `read` report it as `orientation` (`method` = `marker`, or `api-default` if it was not found; share of marker pixels in the first and last rows; graphics API).

## Late-entry room diff (`harness room-diff`, `harness late-entry`)

Pooled objects in use in DontDestroyOnLoad that are drawn or collide are part of the snapshot and are matched with the other game's by name and
place, so the host's pooled projectile and the client's copy in the room are one object (needs the plugin with `room/state` pool objects).

A one-time event (boss intro, phase change) changes the room only for players who are there at that moment. `room-diff` finds what a player who came LATE is missing, by comparing the
complete state of the room in two games. Informational only: the exit code does not depend on findings.

```
harness room-diff --host pc-a --client pc-a-2 [--baseline DIR] [--out DIR] [--gap 2]
harness room-diff --replay DIR [--baseline DIR] [--out DIR]
harness late-entry --host pc-a --client pc-a-2 --boss lostlace [--scene S] [--gate G] [--after 15] [--admin pc-a] [--var k=v]...
harness late-batch --host pc-a --client pc-a-2 --bosses all|lostlace,mossmother,... [--out DIR] [--retry-failed] [--after 15] [--admin pc-a] [--var k=v]...
```

- **Plugin `room/state`** (read-only): every object of the loaded scenes, active or not (not DontDestroyOnLoad: hero, HUD, cameras; not SSMP's remote players): position, scale,
  renderer enabled/alpha/sprite, NestedFadeGroup alpha, colliders, PlayMaker FSMs with bool/int/float/string variables, Animator/tk2d animation, playing particles and audio,
  CameraLockAreas. Plus settings: darkness level, hero vignette and light, ambient light, scene colour and saturation, blur, camera zoom, mode and limits, HUD visible, hero control, screen fade,
  time scale, music cue, audio snapshots. The walk takes about `budgetMs` (4) per frame; the result is gzip + base64.
- **`room-diff`** takes both games twice, 2 s apart. What changed between the takes in either game is left out. A synced entity is its live copy in both games (the scene host's
  original, the other game's "(Clone)"). Report `summary.md`/`summary.json`, sorted: settings, visible, colliders, FSM states, the rest (FSM variables, animation, audio, and
  everything inside objects that are off in both). Children of an object that differs as a whole (active, missing, scale, fade alpha) are one finding with it.
- **Report order:** room settings that differ (both values) on top, then objects.
- **`--baseline DIR`** (an earlier `room-diff` directory where the client was in the room from the START): the report splits into "Only with late entry" and "Different whenever a
  player enters second" (differs in the baseline too: a fault of its own, e.g. a darkness level only the scene host gets). Variables and animations match by name alone;
  everything else only with the same two values.
- **Noise**, counted in `summary.md` and listed with the reason in `summary.json`: FSMs of a synced copy (off, the host drives it); place and looks of objects off in both games;
  another frame or instance of the same picture (names equal but for the trailing number); the place of a particle emitter holder; an object only one game has that is switched
  off or has nothing on it; a spawned effect (a "(Clone)" made at runtime) that only the host still has, older than every copy of it that both games have, with no collider on and
  no sound (thrown before the client entered). An object hung under another parent in one game (same name, same place) is compared as one.
- **Intro leftovers** are one line: what lies under an object named like an intro (intro, title, emerge) and cannot be seen, heard or bumped into in either game (trigger
  colliders and FSM states do not count). Anything visible, audible or solid on one side keeps its own line.
- **`late-entry`**: run 1 has both players in the room before the fight starts (`boss-start` with `otherInstance`; automatic scene recipes are off, so the host's arrival does not
  start it early; the boss's recipe runs after both are in), run 2 starts the fight with the host alone and lets the client enter `--after` seconds later. Before each snapshot
  the client is moved to the host's spot. Snapshots 8 s and 60 s after entering (baseline: the same times after the fight start), in `<out>/baseline-early|later` and
  `late-early|later` (report in the latter). The host is the scene host and first in both runs: a run with the client first would swap the roles and is not done.
  Boss data from `data/bosses.json`; a boss without a scene there, or not listed, runs with `--scene` (and `--gate`; `--boss` is then the boss entity's name).
  `--var` is passed to `boss-start`. It leaves the fight and god mode as they are: run `boss-restore` afterwards.
- **`late-batch`**: `late-entry` for each boss of the list (`all`: every entry of `data/bosses.json`; those without a scene, without an arena, with a guessed or slow scene are
  listed as skipped). After each one both games go to the staging scene and `boss-restore` runs. Table in `<out>/summary.md`: boss, settings lines, late-only lines (both late
  snapshots together), result (`ok`, `fight not started (run N)`, `error: ...`), minutes. A failed start does not end the batch; a boss that cannot be put back does (the next
  would start from changed values). The same command with the same `--out` goes on: it first puts back what is left changed, then runs the errors and the bosses not yet run
  (`--retry-failed`: also those whose fight did not start). About 4 minutes a boss.

**Cannot see:** material properties other than the sprite texture and `_Color` alpha (shader values, property blocks, colour tints), DontDestroyOnLoad objects (HUD, camera
children, the hero apart from the settings above), static and private C# fields, delegates and subscribed events, coroutines, FSM variables of other types, what a NestedFadeGroup
mixer computes, audio volumes, and a mixer snapshot set before the plugin started. A walk takes many frames, so a snapshot is not one instant. Something that alternates with a
period of the gap can look constant.

## Memory over a long session (`harness memory-loop`)

```
harness memory-loop --host pc-a --client pc-a-2 [--rooms A,B/gate,C] [--rounds 5] [--fixed Bay_01] [--dwell 5] [--settle 3] [--out DIR]
```

`perf/memory` (one game, `harness call pc-a perf/memory`; `collect=false` to skip the collection) runs `GC.Collect` and `Resources.UnloadUnusedAssets` first, which
hitches the game, and reads managed, Mono and Unity memory, how many objects of the usual leaking kinds are loaded, the most frequent GameObject and Material names
and the harness's own buffers. `memory-loop` reads it in one fixed room, walks both games (host first) through rooms with enemies and reads it there again after each
round. `summary.md` has one table per game; "rises every round" counts from the first round on, because the first visit fills caches. Readings: `memory.jsonl`.
While it runs, save writes are blocked (`save/block`) and god mode is on; rooms, god mode and saving are put back at the end, also after Ctrl+C. After a hard kill:
`save/block on=false` and `hero/godmode on=false`. No boss is started (`noRecipes`). The harness has no switch for its event buffer (20000 events at most, config
`Events.EventBufferSize`); its count and text size are in the table.

**Meshes.** `perf/memory` also gives the most frequent mesh name/`hideFlags` groups (nameless ones also by vertex count and bounds size) and the orphans: meshes held by no loaded `MeshFilter`, `MeshCollider`, `SkinnedMeshRenderer`, tk2d sprite or TextMeshPro text. `memory-loop` lists the groups that grew, those rising every round first. A mesh survives `UnloadUnusedAssets` without a holder only with `DontSave` / `HideAndDontSave` in its flags.

**Without the mod's sync:** `harness memory-loop --offline pc-a --slot 7` (game at the main menu) loads the hidden slot and runs the same rooms unconnected; `offline/allow` keeps SSMP from returning it to the menu, only in slots 5..8 of the multiplayer folder. It ends at the menu, without saving.

**Who makes the orphans (`perf/mesh-census`).** `harness call pc-a perf/mesh-census action=on` records every mesh a 2D Toolkit sprite or text makes from then on: owner, parents, scene, method, calling methods, whether the owner was active. `... action=read` (collects first) groups the orphaned meshes by owner, caller and fate; `... action=off` stops and forgets. Off by default; it uses Harmony postfixes, so do not judge frame rates while it is on.

**Candidates for the mesh growth of kit 38 (+140 a round on a host, also alone; unconfirmed, from reading code).** The pattern to look for: a mesh made on an object that never woke up gets no `OnDestroy`. Line numbers: game 1.1.33502 decompiled, mod at c0faf00.
- Candidate: `TMProOld/TextMeshPro.cs:201-211` and `TMP_SubMesh.cs:193-200`: the getter makes a `HideAndDontSave` mesh on first use; `OnDestroy` (`TextMeshPro.cs:572`) is its only release.
- Candidate: tk2d (`TeamCherry.TK2D.dll`, only stripped here, not read): `tk2dSprite.Build` / `tk2dTextMesh` on a never-woken sprite, if it behaves as the public tk2d (a `DontSave` mesh, released in `OnDestroy`).
- Candidate (mod, per room, also alone): `Game/Client/Entity/Entity.cs:266` clones every enemy; a clone of a switched-off enemy never wakes, so anything that builds its sprite or text later leaves a mesh. `EntityManager.cs:622` and `EnemyDeathEffectsAccess.cs:148` pre-instantiate corpses in each room (switched off).
- Candidate (mod, connected only): `Entity/Action/EntityFsmActions.Misc.cs:206` `ForceBuild()` on `GetComponentsInChildren(true)`, switched-off sprites included; `EntityFsmActions.Visual.cs:785,811` set `sprite.color` on whatever the target is.
- Candidate (game, only its rooms): `CogCylinderPuzzleCog.cs:102` and `HutongGames.PlayMaker.Actions/GetVertexCount.cs:55` read `MeshFilter.mesh`, which copies.
- Unlikely: `PlayerManager.cs:535` (`meshFilter.mesh`) runs once per pooled player container, not per room; `GrassSprite.cs:58` and `WaterPhysics.cs:161` release their meshes.

## Fights step by step (`harness fight-batch`) and the ledger

```
harness fight-batch --host pc-a --client pc-a-2 --bosses all|mossmother,lace1,... [--out DIR] [--retry-failed] [--admin pc-a] [--var k=v]... [--ledger --by A [--kit 25]]
```

Per boss, with `boss-restore` between the fights; options, resume (`--out` again) and "a boss that cannot be put back ends the batch" as `late-batch`. Start and kill are the
`boss-start` and `boss-defeat-shared` flows with the vars of `gen-plan boss-matrix`. Every step is PASS, FAIL or NOT TESTED; NOT TESTED means the harness could not get there
(no answer, no fight, no kill) and says nothing about the mod. `<out>/summary.md` and `summary.json`; per boss `steps.json` (with what was seen) and `flows.log`.

Special cases, from runs on disk and not yet tried in game: a dialogue box after a win is pressed through (`jump`); a boss with `fsmBoss` in `bosses.json` (Father of the Flame: no health object) is read from its FSM, its damage step is NOT TESTED and only the scene host finishes it, by an FSM event; a scene with every gate off is entered by the data's gate; a player with no floor spot is set down where the other one stands (Nyleth's shaft).

| step | what is looked at |
|---|---|
| start | both in the arena, living boss on both; a boss title FSM watched on both; forced when events had to be sent |
| fight | 20 s: boss position within 4 units and same health; the scene host's boss does something |
| damage | hits (`entities/damage`) from each player lower health on both |
| death | by the server's boss death mode (`/set bossdeath`, read, never changed). Normal: each player killed through `TakeDamage`, respawns, is brought back: same boss and health, control, health display, camera, doors. Spectate: a real hit, `boss_fight_started`, then the death: the dead player watches the living one (`spectate_started`, no respawn while the fight runs), then the living one is killed too: `spectate_ended`, both at the bench with control and HUD. Memories and Steel Soul: bench, as Normal. RespawnOutside: NOT TESTED |
| takeover | the scene host loads the staging scene: the other game runs the boss, no reset, not frozen for 24 s, traffic; then back: one boss, same health |
| killhost / killclient | the kill flow by that player, then what both games show: dead, doors, control, corpses, defeat flag |
| exithost / exitclient | after that kill both players leave by a normal exit (`hero/goto gate=`, or the ending takes them out) within 60 s; else FAIL "stuck" with position, control, shut gates and `stuck-*.jpg`, then freed by a scene load. NOT TESTED when the only way out is up |
| room | leave and re-enter: no boss, no shut doors. A boss the game had not saved 20 s after the kill (saved only by a later step): the tool saves the flag (server and both multiplayer saves, put back after the boss); then a beaten room is PASS (part), anything else NOT TESTED. NOT TESTED for a boss without a defeat flag |
| reward | defeat flag on both; `rewardFlags` of bosses.json when a boss has them (none has yet); NOT TESTED when the tool had to save the flag |

**A boss that stands still** (same place and state for about 15 s; resting, hiding and summoning end before that) is not fighting. In the fight watch: both heroes walk past it, then its
start events are sent; still asleep = every step NOT TESTED ("boss never woke"), nothing into the ledger; the second fight (killclient) is checked the same way. A boss that stops
while a player is dead or after the return = that death FAIL; one that already stands still before the host leaves = takeover NOT TESTED. `harness fight-batch --recheck DIR
[--out FILE]` applies this to an earlier run's `steps.json` and lists the ledger entries that would change (writes nothing).

**Gates, arena, stopping.** A scene is entered by a gate it has: `bosses.json` names one, the real list is read from the loaded scene (`scene/map`), a side gate wins over a top or
missing one, and a load that failed is not repeated with the same gate (`/unstick` first). A load that ends settled
(PLAYING) in another room for 5 s stops at once with "arrived in X instead of Y" (no `/unstick`), and the look at the gates before a fight
is made with the boss not beaten (flags and saved arena state reset, then put back). `--stop --host X` (fight-batch or late-batch) ends that host's running batch after its current boss is put back; do not pkill. A SceneData room mark
that will not go back, also after a second try from Bone_04, is a warning under "Restored extra" and is no longer compared in that folder; anything
else still stops the batch. Doors shut after a kill are looked at again after 15 s and named. A placed hero goes to a floor at the level a hero stands on before a lower one, not into water, and another spot is tried when it does not
stay put. A fight that ends with a talk or Bind prompt (Tormented Trobbio, Grand Mother Silk) is NOT TESTED "waits for a prompt". A returning hero is put where they (else the other player) stood, same x and height; if neither works, or a hero set down beside a
gate is not there a moment later, the check is NOT TESTED, as is a camera off a hero the tool itself moved to another height. A step counts only when both players stand inside the arena; an impossible box (the boss
waiting above the ceiling) is refused and the battle gates are used. With `all`, bosses with an open softlock (crustking, nyleth, karmelita-memory, widow) are skipped; named, they run.
Ctrl+C or kill puts the running boss back before quitting (a second Ctrl+C quits at once); after a hard kill the next run with the same `--out` does it first (`open-restore.json`),
for `late-batch` too. A softlock found by the exit step makes that kill `broken` in the ledger.

**Baseline (both batches).** Before the first boss the state of both games (PlayerData, SceneData items, quests, the named lists: collectables, relics, tools, journal) and the server's
values of the listed bosses go to `<out>/baseline.json`. After every `boss-restore` it is read again; what differs is put back and listed as `restored extra` (summary json and
summary.md). What does not stay is tried once more with both games in another room. What differs even then ends the batch only when it matters for a boss of the batch: its
defeat, encounter, reward and required flags, story bundle flags, anything that reads as progress (defeated, encountered, killed, has*, act*), the items of its room, quests,
named lists and the server's values. Anything else is a remark under "Restored extra" and the next steps run; so are the fields the game sets by itself
(`BatchBaseline.SelfSetting`, now `skullKingWillInvade`), with the reason. At the end of the run everything that differs from the baseline, remarked or left values
included, is listed under "Final put-back" in summary.md and in `<out>/final-putback.txt`. Left out: `LastSetFieldName`, position, bench, clocks, geo, health and silk in hand, the staging scene's items. Not covered: PlayerData
lists without names (visited rooms and the like), a new persistent number, the server's values of keys no listed boss declares and that did not change in a game. The named
lists need a plugin with `playerdata/named`; with an older one they are skipped with a warning.

**Not covered:** what a player sees or hears (attack animations, effects, sounds, music, a death animation), a title drawn by the HUD only, kills by real nail swings (hits are
`entities/damage`), health scaling being the right number, partners of a two-body boss outside the kill, the mod's Spectate / Respawn outside death modes (death step: normal mode).

`--ledger` (both batches) writes into `tools/status-report/track.py`: PASS = ok, or partly when only part was seen or the start was forced; FAIL = broken; NOT TESTED is not
written. A new ok does not replace `broken` or `partly` somebody else recorded, and a `partly` that only means "not all of it was seen" replaces no result (both are printed). `late-batch` writes the check `late`: ok when nothing differs, partly with the number.
A boss in which a request did not get through (and did not come out well) is put back and run once more.

## Animation window

F8 in a game with the plugin enabled (also without a daemon, the mod or a connection) opens a window with every clip of
Hornet and her effects: play, pause, step through frames, star, copy names, see what she plays now, and put clips,
waits, black fades and the mod's cocoon effects into a sequence. While a clip or sequence holds her she cannot be hurt.
Stars and the sequence are kept in `ssmp/animation_window.json` beside the single-player saves. It asks the mod (by
reflection) only whether she may be taken over: not while down, watching, out of a run, in a boss fight or during the
take of a cocoon. While the search field has the keyboard, and while the mouse is over the window, the InControl actions
of the game and of the mod (its chat key among them) are switched off. Events: `anim_play`, `anim_sequence`, `anim_end`.

## Status overlay: what is the agent doing? (`ui/label`, `harness label`)

Every harness-enabled game instance draws a small semi-transparent panel (Unity IMGUI, Repaint events only, so it never takes
input) so the human owner can glance at any window. It always shows the instance name, role (agent-set, else SSMP scene host/client),
the last command the plugin executed (`scene/load Bay_Fort_03`; `ui/label`, `ping`, `status`, `events`, `help`, `log` are not shown as
last action) and a heartbeat `last command 12s ago`, computed in-game (green; amber after 60 s, red after 5 min, so a dead or
wandering agent is obvious even when the game is idle). Optional fields, hidden until set: **title**, **description** (about 2
wrapped lines), **phase**, **progress** (`cur/total` plus a bar), **ETA** (counts down), and a **toast** that fades after N seconds.

- Plugin command `ui/label`: merge-sets `title`, `description`/`desc`, `phase`, `role`, `progress` (`"3/10"`, `{current,total}`, or
  `current`+`total`), `eta` (seconds, or `"12m"`, `"1h30m"`, `"5:30"`), `toast` (+`toastSeconds`, default 5), `visible` (bool).
  A field set to `null`/`""` is cleared; `clear: true` (all) or `clear: ["phase","eta"]`. Returns the current state.
- CLI: `harness label <inst|all|a,b> --title T --desc D --phase P --progress 3/10 --eta 12m [--role R] [--toast T --toast-seconds N]
  [--clear | --unset phase,eta] [--hide|--show]`. Same thing as `harness call <inst> ui/label '{...}'`.
- Automatic: `harness session` sets title = plan name, phase = `[unit] step id: name`, description = the step's `description` (else a
  short summary), progress = step i/n and ETA (average wall time per finished step x remaining) on every instance of the step's unit,
  and on all connected instances for global steps (sleep, checkpoint); it ends with a toast. Flows set the phase to the current flow
  step name and the description to the flow's `description` (standalone `harness flow`/`run` also set title and i/n). The census sets
  `Census: scene X (i/n)` plus progress/ETA on the visiting instance. Updates are fire-and-forget, ordered per instance and never fail
  a run; `HARNESS_NO_OVERLAY=1` turns them off; an instance with an older plugin is skipped.
- **Drivers: when you investigate by hand (no session/flow doing it for you), set a descriptive label first and update it as you go**,
  e.g. `harness label all --title "Boss sync: Moss Mother" --desc "Checking clone hp on client after host phase 2" --phase "step 3 of 5"`.
  Say what you are testing and why in plain words; the owner reads this instead of asking you. Clear it when you are done.
- Config (`ssmp-test-harness.cfg`): `Overlay.Enabled` (default true, but only drawn when the harness itself is enabled; never in
  normal play), `Overlay.Corner` (TopLeft/TopRight/BottomLeft/BottomRight, default BottomRight), `Overlay.Scale` (1 = readable at
  1080p, scales with window height), `Overlay.ToggleKey` (default F9; hides/shows locally).
- `screenshot` hides the overlay while capturing by default so evidence stays clean; pass `hideOverlay=false` to include it.
- Overlay code is fully wrapped; styles/textures are cached and the text is rebuilt at most once a second.

## Driver guide: fixing blocked scenarios live (reflect, overrides, recipes)

**Which tier to run.** Drivers run `--tier normal` for routine sessions (`gen-plan ... --tier normal`, or `harness session PLAN --tier normal`): it skips what passed and is
unchanged since, re-runs what is new/failed/stale and a 5% canary sample. Use `--tier quick` for a 15-minute smoke after a small change, and **`--tier full` before real play**
(release gate, nothing skipped). Check `harness ledger stale` / `ledger show` to see why a unit runs; a unit that keeps failing is rerun every time until it passes. Do not
`ledger reset` to hide a failure; reset only after the check itself changed. See [Test tiers & speed](#test-tiers--speed).

When a flow is blocked by something the harness does not know yet (an unskippable cutscene, a boss trigger that never fires, a
scripted gate), the driver fixes it during the session with generic commands, and makes the fix permanent as data. No plugin build,
no kit redeploy, no CLI rebuild.

**1. Discover**

* `go/find {"name":"*Gate*","component":"PlayMakerFSM"}` (glob on name, `path`, `contains`, `scene`): paths, active state, components, `instanceId`.
* `fsm/list {"match":"Battle Scene|Boss"}` / `fsm/state` (one line per FSM) / `fsm/vars` / `fsm/full-snapshot` + `fsm/list compareTo=` to see what changed.
* `reflect/get {"type":"HeroController","member":"instance.cState.transitioning"}` (static) or
  `reflect/get {"go":"Scene:/Boss/Control","component":"BossController","member":"phase"}` (instance; `index` picks among several matches).
  Members are nested paths with indexes: `list[2].name`, `dict[key]`. `reflect/denylist` shows what is refused.

**2. Fix** (each is undoable with `reflect/undo` / `reflect/undo mark=NAME`, and emits an `[SSMP-TEST]` event)

* `fsm/send {"path":..., "fsm":"Control","event":"SKIP"}`, `fsm/set-state {... "state":"Idle"}`, `fsm/set-var {... "name":"x","value":3}` (type from the variable).
* `reflect/set {"go":...,"component":...,"member":"a.b","value":...}` (enums by name, vectors `{x,y,z}`, GameObject by path), `reflect/call {..., "member":"Method","args":[..]}`.
* `go/set-active {"go":...,"active":false}`, `component/enable {"go":...,"component":"Collider2D","enabled":false}`, `cutscene/skip`.
* `wait/until {"fsm":{"match":"Gate","fsm":"Control"},"value":"Open","timeoutMs":8000}`; sources: `reflect`, `fsm`, `hero:"controllable"`, `playerdata`, `scene`, `go` (match count); `op` eq/ne/gt/ge/lt/le/truthy/falsy/exists/contains/matches. Error `wait_timeout` when not met.
* Use `undo/mark {"name":"m"}` first; `reflect/undo {"mark":"m"}` reverts all reflect-family changes since.

**3. Persist**

* New or changed flow: write it to `~/.local/share/ssmp-harness/flows/NAME.json` (`HARNESS_OVERRIDE_DIR` moves the root). Check with
  `harness flows validate NAME`, run with `harness flow NAME`. Override files shadow the shipped file of the same name and are re-read on every run;
  the same holds for `plans/`, `data/` (e.g. `data/bosses.json`) and `scenes/` (scene lists). `harness flows` marks overrides.
* **Recipe** = command sequence that runs automatically after a `scene/load` of a matching scene (by any flow, plan or `harness call`) and for bosses
  placed in that scene by `data/bosses.json`. File `recipes/<Scene or boss id>.json`:
  `{"description":"..","scene":"Tut_03","settleMs":1000,"steps":[{"command":"fsm/send","args":{"match":"Cutscene","fsm":"Control","event":"SKIP"},"optional":true},{"sleepMs":500}]}`.
  `${scene} ${boss} ${instance}` are substituted. A failing non-`optional` step stops that recipe (shown as `recipes.failed` in the scene/load response and on stderr).
  Explicit use: step `{"do":"recipe","on":"game","name":"X"}` (or `scene`/`boss`), `harness recipes run NAME --instance I`. Disable one with `"disabled": true`;
  `HARNESS_NO_RECIPES=1` turns the hook off, `"noRecipes": true` in scene/load args skips it once. Boss flows that do not call scene/load (already in the scene) need the explicit step.
  `harness recipes list|show|validate`. Make it permanent in git: `harness recipes export [--to REPO] [--all]` copies the override files into the repo's
  `recipes/` (`--all`: also flows/data/plans); then review and commit. Never commit game files or decompiled source.

**4. Safety rules**

* In the default (single-player) save folder every mutating reflect/go/component/fsm op is refused (`default_saves_protected`, same SaveGuard as playerdata/set); reads work.
  `reflect/call` counts as a mutation unless the method name looks like a getter (Get*/Is*/Has*/Can*/Find*/To*).
* Denylist (any folder): types in `System.IO`, `System.Diagnostics` (Process), `System.Reflection` (Assembly.Load...), `System.Runtime`, `System.Net`, `System.Security`,
  `System.Type/Activator/AppDomain/Environment/Delegate/GC/Console`, `UnityEngine.Application/PlayerPrefs/JsonUtility/Resources/Windows/Networking`, `BepInEx`, `HarmonyLib`,
  `MonoMod`, `Mono`, `SSMPTestHarness`, `Newtonsoft`, and any type whose simple name starts with Platform or contains
  SaveGame/SaveSlot/SaveProvider/SaveManager/SaveRestore/FileUtil/FileSystem/Storage; members whose names start with
  Save/Write/Delete/Erase/Quit/Exit/Kill/Serialize/Deserialize/Dump/ClearSave/ClearSlot or contain SaveGame/SaveSlot/SaveFile/WriteSave/DeleteSave/LoadAssembly/LoadFrom/LoadFile/Process/Shell.
  Checked on every hop of a member path and on the declaring type of the member (`reflect_denied`). Source: `SSMPTestHarness/Shared/ReflectGuard.cs` (tested by `harness selftest`).
* Prefer the narrowest fix (fsm/send of the game's own event) over raw field writes; test with `undo/mark` set; do not leave unrecorded fixes in the session:
  anything that worked goes into a recipe, anything that did not gets reverted with `reflect/undo`.

## What `harness flow` refuses

A flow always runs. Before anything is done it refuses: an option it does not know (to only check or show a flow use `harness flows validate NAME` / `harness flows NAME`); and, while any connected game is connected to or hosting a session, a flow without `--instance NAME`. A multi-instance flow takes its games from its variables: while a game is in a session, name them with `--var` (none of them may come from a default that is in a session).

## World-bound saves (mod branch feat/worlds)

A session is a world (`<save dir>/ssmp/instances/<instance>/worlds/<folder>/save.json`) plus characters; a game's slot is only a cache (`.../worlds-cache`). Single-player saves and the old `ssmp/user{N}.dat` slots are not used by a session.

**Hosting and joining.** `host`, `join`, `two/three/four-player-up` and `third-player-join` work with both kinds of mod. With world saves they call `ssmp/world-pick` (no menus, no restart), host/connect without a slot and wait with `ssmp/world-wait` for `world_character_loaded`; a refusal or timeout fails the step with SSMP's message, and the names are cleared again so that the menus can be tested. Variables: `hostWorld` (default `pair-<host instance>`), `hostCharacter`, `clientCharacter`, `thirdCharacter`, `fourthCharacter` (default: the username); `last` = what that game took last. The slot variables are ignored. Each instance gets its own folder of worlds (`ModSettings.DevWorldsFolder` = the instance name; the game forgets it at a restart, every host/join sets it again), so several games of one PC do not share worlds, mirrors or character caches. For the menus: `harness call pc-a ssmp/world-pick '{"clear": true}'`.

**World snapshots** (main menu, no session; `folder=` picks another instance's folder, `shared` the normal one; a world that a game has open is refused):

```
harness call pc-a world/list
harness call pc-a world/snapshot '{"world": "pair-pc-a", "name": "boss-ready"}'
harness call pc-a world/restore '{"name": "boss-ready"}'                 # same world ID; other copies of it and its cached saves are moved away
harness call pc-a-3 world/copy '{"fromSnapshot": "boss-ready", "to": "pair-pc-a-3"}'  # new world ID, one per pair
harness call pc-a world/delete '{"world": "NAME"}'                       # to worlds/deleted
harness flow world-convert --var instance=pc-a --var name=NAME --var hostSlot=5 --var guestSlot=6   # old slots to a world snapshot, slots only read
```

`world-convert` makes the world in the folder of worlds `convert` (`ssmp/instances/convert/worlds`, not the instance's own) and its result is the world snapshot: take it from there with `world/restore` or `world/copy`. A second conversion under the same name needs `--var replace=true`.

**Resetting a test.** The world is now written to disk by the server: restoring slot files does NOT reset boss defeats or other world flags. Use `world/restore` (or `world/copy`) before hosting. In a running session `/worlddata set` and a `playerdata/set` on the HOST reach the world; from a guest the server only takes progress (a flag becoming true, a larger number, a grown set), so reset flags on the host or with `/worlddata`.

**Export** (the only thing that writes a single-player slot) raises the save alert unless expected once for exactly that slot: `harness saves expect-export --slot 3 --reason "..."` (a slot that holds a save additionally needs `--allow-occupied`).

## Save snapshots (`save/snapshot`, `save/restore-snapshot`)

Putting a test save back key by key (`playerdata/restore`) misses everything the game changed meanwhile. A snapshot copies the multiplayer slot files byte for byte and puts them back the same way:

```
harness flow save-snapshot --var name=boss-ready --var slots=2,3,4     # slots empty = every slot that has a user<N>.dat
harness flow save-restore  --var name=boss-ready --var slots=3,4        # slots is REQUIRED; --var dryRun=true checks only
harness call pc-a save/snapshots                                        # list (also the pre-restore-* backups)
```

Files per slot N: `user<N>.dat`, `user<N>.dat.bak*`, `user<N>_<version>.dat` and `Restore_Points<N>/*restoreData*.dat`. `shared.dat`, `user.dat` (slot 0) and SSMP's own settings in the same folder are never read or written. Snapshots live in `%LOCALAPPDATA%/ssmp-harness/save-snapshots/snapshots/<name>/{manifest.json,files/}` (config `Saves.SnapshotDirectory` or env `SSMP_HARNESS_SNAPSHOT_DIR`; shared by every instance on the PC so one can snapshot and another restore). Every file is hashed (sha256) at the source, after the copy, in the manifest, before a restore and again after it.

Safety (all in the plugin, `Shared/SaveSnapshotPolicy.cs` + `Game/SaveSnapshotCommands.cs`; no override flag):

- Only SSMP's multiplayer save folder (`<default save dir>/ssmp`) is touched. Refused (`default_saves_protected`) when SSMP cannot report it, when it is not the `ssmp` subfolder of the default folder, or equals/contains the default folder. The snapshot folder must lie outside both save folders. Names are one plain folder name (`[A-Za-z0-9._-]`, no `..`); slots are 1..4 (slot 0 and unknown slots refused; 5/6 are the [hidden test slots](#hidden-test-slots-5-to-8-five-to-eight-games)); manifest paths are resolved with a traversal check and must be files of the slot named.
- Restore only at the main menu, not connected to or hosting an SSMP server, no scene load or save running, only for the slots named, only slots the snapshot holds. The `save-restore` flow additionally refuses unless EVERY connected instance reports the main menu, no transition and no SSMP connection (four games share the folder). Run `to-main-menu` on each first.
- Before overwriting, the current files of those slots are copied to a snapshot `pre-restore-<utc>-<name>` (named in the result as `backup`). Writes go to `<file>.harness-tmp`, are hash-checked, then swapped in with `File.Replace`/`File.Move` and hash-checked again. Extra live files of the slot that the snapshot lacks are left alone (`leftInPlace`). A mid-restore failure reports how many files were done and the backup name.
- Snapshots are never deleted: an existing name is refused (`replace=true` moves the old one to `replaced/`); only the temp folder of a failed snapshot is removed. An exclusive `.lock` file in the snapshot folder serialises concurrent calls from several instances (20 s wait, then `lock_busy`).
- After a restore the slot buttons' preview caches are cleared; re-enter the save menu to see the new slots. A game that is at the main menu has no slot loaded, so nothing in memory is stale.

## Hidden test slots 5 to 8 (five to eight games)

The game has save slots 1..4. For tests with 5 to 8 games the harness plugin (never the SSMP mod that players get) adds slots 5 to 8. They have no UI: no button, nothing in the slot selection. Files are the game's own names (`user5.dat`, `Restore_Points5/`) in `<default save dir>/ssmp`.

- They exist **only while SSMP's multiplayer save folder is stably active**, asked again at every call. The plugin patches `Platform.IsSaveSlotIndexValid` for that; with the default folder the game's answer is unchanged and every command refuses 5..8. `allowDefaultSaves` does not open them. Slot 0 and 9 upwards stay refused; slot 1 and default-save protections are unchanged.
- At the main menu the multiplayer folder is only active while SSMP's multiplayer menu is open. For `save/snapshot`, `save/restore-snapshot`, `save/empty-slot` and `save/read` (file/snapshot/list) with 5..8, run `ssmp/open-menu` first; the `save-snapshot`, `save-restore`, `save-empty-slot` and `manual-session` flows do it themselves. `save/snapshot` without `slots` includes 5..8 only while the folder is active (otherwise `notIncluded` names the hidden slots that hold files). Every flow that ends outside that menu (and every `to-main-menu`) closes it again: before a `save/restore-snapshot` call into 5..8 after any flow, run `ssmp/open-menu` again.
- New game in an empty slot: the `host` flow with `newGame=true`, or `join` with `joinNewGame=true`.
- Copy a save into 5..8: snapshot the source, then restore with `fromSlots` (one per entry of `slots`, another source is allowed for targets 5..8 only):

```
harness flow save-snapshot --var name=src34 --var slots=3,4
harness flow save-restore  --var name=src34 --var slots=5,6 --var fromSlots=3,4
```

- Joining on 5..8: SSMP's `/joinslot` stops at 4, so the `join` flow sends `/joinslot ask` and picks the slot itself when SSMP shows its selection. `SSMP_JOIN_SLOT` / `--ssmp-join-slot` must not be set on that game.
- Add a game to a running session (nobody else leaves): `harness flow third-player-join --var instance=pc-a-5 --var slot=5` (`--var joinNewGame=true` for an empty slot; again with `pc-a-6`, `slot=6` for the sixth, and so on up to `pc-a-8`, `slot=8`). `two-player-up` / `three-player-up` / `four-player-up` start over from the main menu.
- `gen-plan` defaults: `pc-a-5` = slot 5, ... `pc-a-8` = slot 8. Pair C = `pc-a-5:pc-a-6` (port 26962), pair D = `pc-a-7:pc-a-8` (port 26963), opted in with `--pairs`. A session of one of these pairs needs its slots and port given to the flows:

```
harness flow two-player-up --var hostInstance=pc-a-5 --var clientInstance=pc-a-6 --var hostSlot=5 --var clientSlot=6 --var port=26962
harness flow two-player-up --var hostInstance=pc-a-7 --var clientInstance=pc-a-8 --var hostSlot=7 --var clientSlot=8 --var port=26963
```
- `display/monitor` has four window corners per monitor, so games five to eight go on another monitor than the first four.
- The mod's "import single-player saves" (`/mpsaves import`, and its first-time prompt) asks the game which slots exist, so while it runs it also looks for `user5.dat` (not 6..8: it stops at the game's slot count) in the default folder (read only; the game never writes one there).

## Manual play session (a person is the host, an AI companion is the client)

For a session where you play on pc-a and the companion plays on pc-a-2, both on fresh saves and both in windows (so the companion's window can be dragged to a second monitor):

```
harness flow manual-session                      # pc-a = you (slot 3), pc-a-2 = companion (slot 4); both games at the main menu
harness flow manual-session --var hostOpening=play            # you play the opening cutscene (default: skipped)
harness flow manual-session --var snapshot=before-manual1 --var width=1600 --var height=900
...play...
harness flow manual-session-end                  # the companion leaves; YOUR game is left alone
harness flow manual-session-end --var leaveHost=true --var restore=true   # also take your game to the main menu and put the slots back
```

What `manual-session` does, in this order, and stops at the first problem: refuses slot 1 (it holds a copy of the 100% save; only with `--var allowSlot1=true`) and any game that is not at the main menu (`--var toMainMenu=true` takes them there) -> a verified snapshot of every slot -> `save-empty-slot` for the two slots (a second snapshot first, then the slot files are MOVED to `replaced/`, nothing is deleted) -> both windows windowed with a title bar, titled with the instance name -> you host a new game, the companion joins with a new game -> waits until both are in the same room (Tut_01): the companion binds by itself and is controllable, you only get the cutscene skipped and are left in the opening, Bind is yours -> god mode, time scale, injected inputs, fps cap, difficulty and the overlay label are switched off -> prints what is ready and writes `manual-session.json` in the report folder. The live watch and the companion are not started by it; start them afterwards.

Windows: `harness call pc-a display/window '{"mode":"windowed","width":1280,"height":720}'` (also `borderless`, `fullscreen`; no mode reads the state, `"mode":"release"` puts the original window back). The mode is held while it is active: the game's own switch to fullscreen for videos is undone. Only the game's window is changed; the game's own video settings (`VidFullscreen`) are never written. Unity itself may save the window mode in its own screen prefs: they are saved before the first change and put back on `release` and when the game quits (not verifiable without the game: release before you quit, to be sure).

Monitor: `harness call pc-a display/monitor '{"monitor":1}'` moves the window to another monitor (`{"next":true}` = the next one, no arguments = list them). The index is Unity's order, not the number in the Windows settings.

Empty slots on their own: `harness flow save-empty-slot --var slots=3,4` (main menu only, multiplayer folder only). Getting everything back byte for byte: `harness flow save-restore --var name=<snapshot> --var slots=3,4 --var moveExtra=true` (the files of the new games are moved to `replaced/extra-*`, not deleted; your session's saves are also kept in a `pre-restore-*` snapshot). `harness call pc-a save/snapshots` lists all of them.

## Game commands

**No load on a dead hero.** `scene/load`, the `hero/goto` fallback load, `menu/main`, `ssmp/command /tp` and the companion's exit load and `/tp` never start while the hero is dead, in a hazard death or respawning, or during another transition (a load started then hung the game for good). The commands wait up to 30 s for the respawn to finish, then fail with `hero_dead` / `busy`. The rescue tools (`game/force-menu`, `ssmp/disconnect`, `/unstick`) wait the same for a death or respawn, but then go on.

Commands are sent with `harness call <instance> <command> '<json args>'` or from scenarios. Names accept `/` or
`.` separators. Every command returns `{ok:true, result}` or `{ok:false, error:{code, message, details?}}`; errors
never propagate into the game loop. Commands run as coroutines on the Unity main thread and are cancelled after
`timeoutMs` (default 30 s, set per call).

| Command | Args | Notes |
| --- | --- | --- |
| `ui/label` | title, description, phase, role, progress, eta, toast, visible, clear | In-game status overlay, see "Status overlay". |
| `animation/window` | `open?` | Open or close the animation window (as F8), see "Animation window". |
| `animation/status` | | `open`, `clip`, `holding`, `step`, `steps`, `message`. |
| `animation/play` | `name` | Play one clip of Hornet (clip name or `library/clip` key); `said` holds the answer. |
| `animation/stop` | | Stop and give her back. |
| `animation/sequence` | `action` (`play`\|`stop`\|`copy`\|`clear`\|`add`), `line?` | The window's sequence; `line` is a copied line, a special step or a clip name. |
| `help` | | List commands with descriptions. |
| `crest/list` | | Crests (`name`, `display`, `unlocked`, `hidden`, `visible`, `equipped`, `config`), current/previous crest and whether the hero's config matches the current crest. |
| `crest/equip` | `{name}`, `allowLocked` (default false) | Equips a crest the game's way (`ToolItemManager.SetEquippedCrest` + `SendEquippedChangedEvent`, so HeroController resets its crest state/config) and verifies HeroController's config is the crest's (`crest_config_mismatch` error otherwise: a stale config makes the game die when the hero binds). Save-touching, in the undo log. `reflect/call ...SetEquippedCrest` is refused (pointer to this command; override `allowRawCrestSet=true`). |
| `tools/unlock` | `{name}` or `{name:"all"}` / `{all:true}`, `refill` (default true), `type` (`red|blue|yellow|skill` filter for all) | Unlocks tools in memory by writing the saved tool data (no popup, no replacement of equipped tools; use `tools/equip` afterwards) and refills their ammo to the storage amount. Save-touching: same guard as `tools/equip`. Recorded in the undo log (`playerdata/undo` reverts it). Result: `unlocked`, `refilled`, `alreadyOwned`, `skipped`, `count`. |
| `reflect/get` `reflect/set` `reflect/call` `reflect/undo` `reflect/denylist` `go/find` `go/set-active` `component/enable` `wait/until` `fsm/set-state` `fsm/set-var` `fsm/state` | see [Driver guide](#driver-guide-fixing-blocked-scenarios-live-reflect-overrides-recipes) | Generic live patching; mutations refused in the default save folder, save/IO/process APIs denied. | Several components of the same type on one object: `componentIndex` (default 0) picks one for `reflect/get|set|call` and `component/enable`; results carry `components` (the count) and `componentIndex`, with a `note` when there are several and none was chosen; `go/find` lists `componentCounts`. (`index` still selects among several GameObjects of the same name.) |
| `ping` | | Liveness. |
| `status` | | `harness` (version, instance, transport, injected inputs), `game` (version, gameState, scene, isInSceneTransition, hasFinishedEnteringScene, paused, timeScale, focused), `hero` (position, velocity, health, maxHealth, silk, silkMax, dead, transitioning, invulnerable, invincible, onGround, acceptingInput, atBench (`PlayerData.atBench`, sitting: no input until a direction press), nearBench, ...; `null` outside gameplay), `ssmp` (see `ssmp/status`). |
| `scene/load` | `scene`, `gate?`, `x?`, `y?`, `wait=true`, `method=transition\|changeToScene` | `GameManager.BeginSceneTransition(SceneLoadInfo{SceneName, EntryGateName, ...})`; waits until the scene is active and entered, then optionally places the hero at x/y. |
| `hero/position` | `x?`, `y?`, `snapCamera=true` | Get, or set (resets motion, sets transform + rigidbody, snaps camera). |
| `hero/set` | `health?`, `silk?`, `invincible?`, `infiniteAirJump?`, `refillHealth?`, `refillSilk?`, `x?`, `y?`, `snapToFloor=false` | Health/silk via `HeroController.AddHealth/TakeHealth/AddSilk/TakeSilk` (keeps HUD in sync); invincibility via `PlayerData.isInvincible`. `snapToFloor`: the feet go onto the standable floor (2.5 units headroom) NEAREST to y in the column x (searching 6 above to 60 below; `floor=below`: the first floor at or below y+0.5, as before) (`applied.floorY`), e.g. a spot from `scene/map full:true` `standable`. |
| `hero/godmode` | `on?` (aliases `enabled`/`enable`/`god`; omit to read; unknown args are rejected `bad_args`; the result has `requested`, and `godmode_failed` if the state did not change) | The game's own debug invincibility, `CheatManager.Invincibility = FullInvincible` (static, not saved; `HeroController.CanTakeDamage`/`TakeDamage` refuse damage; hazards still respawn the hero). `TakeDamage` is still entered, so SSMP's hooks there run as usual; every hit it swallowed is logged as a `harness` event `damage_prevented` (`amount`, `hazardType`, `source`, `scene`), so "no damage" is never silently a god-mode artefact. Shown as `god` in `status`. Default off. Also enforced at `PlayerData.TakeHealth` / `HeroController.TakeHealth` (skipped) and by a per-frame health watch (health that dropped without TakeHealth, e.g. a PlayMaker PlayerData action, is restored); every prevented loss is a `damage_prevented` event with `via` (path), `source` (caller chain or the TakeDamage object), `lastHit`. `healthWatchRestored` in the status. |
| `hero/respawn-wait` | `timeoutMs` (call) | Waits until the hero exists, is not dead / transitioning / hazard-respawning, gameState `PLAYING`, no scene transition, and accepts input (or sits at a bench). Returns `waitedMs`, `wasDead`, `sawDeath`, `scene`, `position`, `health`. |
| `hero/act` | `action=hit\|interact\|pickup`, `x`, `y`, `count=3`, `side=auto\|left\|right`, `distance=1.4`, `aim=auto\|side\|up\|down` (auto: up if the target is > 1.5 units above the hero, else side), `settleMs=400` | Acts on a world object the way a player would: teleports next to it (feet on the floor below), faces it, then `hit`: Attack `count` times; `interact`: Up; `pickup`: walks over it, then Up. If a `Lever` / `Lever_tk2d` / `BridgeLever` is within 3 units of x,y, `hit` tries both facing directions and aim side/up/down (starting with the requested/auto one), reads the lever's live `activated` after each attempt and stops at the first that flips it; the result has `leverAttempts` (aim, facing, stand position, whether it flipped) and `leverWorked`; the steps list the lever components with their `checkHeroRange` window. Returns the stand position and steps. `force=false`: a `hit` at an object that looks song/needolin-activated (object, component, FSM or state names with needolin/song, and no Lever/Lever_tk2d/BridgeLever/Breakable nearby) fails at once with `not_hit_activatable` instead of trying 6 variants. |
| `perf` | `window=5` | `fpsAvg`, `fpsMin`, `frameMsP95`, `frameMsMax` over the window (sampled every frame), `fpsCap` (active harness cap, 0 = uncapped; with the cap on, fpsAvg tops out near it), `vSyncCount`, `targetFrameRate`, GC counts, memory; `net`: the newest SSMP `net_stats` client event (rtt, pktIn/Out, bytesIn/Out, entityIn/Out, entities, isSceneHost, players, scenePlayers; `/netstats` forces one), `netServer`: the in-game server's per-player view (hosting instance). `status.harness.perf` has fps and `net`. |
| `display/window` | `mode?` (`windowed`\|`borderless`\|`fullscreen`\|`release`; omit = read), `width`+`height`, `title=true` | Window mode and size at runtime, held while active (the game's `Screen.SetResolution(..., true)` for videos is undone every frame). Windows: title `<instance> - <original>`. `release` puts back mode, size, title and Unity's Screenmanager prefs. `display/state` reads. |
| `save/empty-slot` | `slots` (required), `allowSlot1=false`, `dryRun` | Moves the slot files away (verified snapshot `pre-empty-*` first, files to `replaced/emptied-*`); main menu only. |
| `perf/fps-cap` | `value?` (0 = off; omit to read) | Get/set the harness frame-rate cap (config `General.FpsCap`, env `SSMP_HARNESS_FPS_CAP`; default 60). Runtime only; re-applied on `sceneLoaded` and by a 2 s check if the game changed vSync/target fps; `0` restores the vSync/target fps in effect before. Emits state event `fps_cap` (cap, previousCap, source=config\|env\|command, vSyncCount, targetFrameRate) and `fps_cap_reapplied` (rate-limited to one per 30 s). Result: `fpsCap`, `applied`, `vSyncCount`, `targetFrameRate`, `originalVSyncCount`, `originalTargetFrameRate`, `reapplies`. Via CLI: `harness call <instance> perf/fps-cap '{"value":30}'`. |
| `saves/hash` | `folder=default\|multiplayer` or `path` | Save files (recursive; the default folder without SSMP's `ssmp/` subfolder) with size, mtime (UTC) and SHA-256, hashed on a worker thread. Folders from SSMP's `MultiplayerSaveLocation` (works while swapped), else the game's `DesktopPlatform.saveDirPath`. |
| `save/read` | `slot` (0..9), `names?` (PlayerData fields), `match?` (regex), `scenes?`, `ids?` (`Scene\|id` or ids; select SceneData persistent items) | **Read-only.** Decodes `user<slot>.dat` of SSMP's MULTIPLAYER save folder only (refused when that folder is unknown or equals the default folder; never writes, never touches live game state) with the game's own path (`GameManager.GetJsonForSaveBytesStatic` + `SaveDataUtility.DeserializeSaveData<SaveGameData>`, in a detached object, so fields missing in the file show the game's default). Result: `exists`, `file`, `size`, `mtimeUtc`, `sha256`, `values {field}`, `items {"Scene\|id": value}`, `missingItems`, `unknown`, `counts` (items in the file per type); at most 1500 entries (`truncated`). Works while a game is running (shared read). |
| `cutscene/skip` | `untilDone=true` | The game's own skip path: while gameState is `CUTSCENE` and `InputHandler.SkipMode` is `SKIP_PROMPT`/`SKIP_INSTANT` (not while it is `NOT_SKIPPABLE*`, e.g. during loading), sets `InputHandler.skippingCutscene` and calls `GameManager.SkipCutscene()` (what a second key press does; for the opening sequence that skips one part at a time). Returns `skips`, `sawCutscene`, `gameState`, `scene`, `stillInCutscene`. |
| `hero/damage` | `amount=1`, `hazard=ENEMY`, `side=other`, `source=harness` (`enemy`) | `HeroController.TakeDamage(source, side, amount, hazard)`, i.e. the hook point of SSMP's difficulty feature. `source=enemy`: the nearest active `DamageHero` hitbox under a `HealthManager` is the source (side from its position, amount defaults to its `damageDealt`; returned as `source`). Returns `likelyBlockedBy` (invincible, god mode, i-frames / `CanTakeDamage()` false). |
| `time/release` | `force=false` | Frees a stalled game clock: when `Time.timeScale` < 0.01 while not paused and the cheat menu is closed, releases every leaked `TimeManager` time control (`_timeControlInstances`) and calls `TimeManager.Reset()`. Cause of the s23 hang "EXITING_LEVEL, sceneLoad waitForFade=true, activationAllowed=false" (Dock_09 -> Shellwood_18 after a forebrothers run): `GameManager.BeginSceneTransitionRoutine` counts its 0.34 s camera-fade timer with the scaled `Time.deltaTime`, `timeScale` was 3.125e-7, so `SceneLoad.WaitForFade` never cleared. `game/force-menu` runs it first, the session recovery runs it before `/unstick`. `status`-style transition diagnostics now include `timeScale` and `timeControls`. SSMP's `/unstick` `time_scale` step only fixes `timeScale <= 0` (not 3e-7). Not verified in game. |
| `game/force-menu` | `save=false`, `escalateMs=20000` | Recovery from a stuck state (e.g. `EXITING_LEVEL` after leaving a memory scene): starts `GameManager.ReturnToMainMenu(willSave, forceMainMenu: true)` regardless of the game state; if not at the main menu after `escalateMs`, `GameManager.DoEmergencyQuit()` (the game's `UIManager.EmergencyReturnToMainMenu`). Give the call a `timeoutMs` of ~60000. Stages: (1) allow fetch+activation of the pending GameManager `sceneLoad` (a fetched scene waiting with allowSceneActivation=false stalls Unity's async scene queue, so Quit_To_Menu never loads) and end pending ScenePreloader operations, then `ReturnToMainMenu(forceMainMenu)`; (2) at 0.4*escalateMs `StopAllCoroutines` on the GameManager, drop `sceneLoad`, clear isLoading/IsInSceneTransition/didEmergencyQuit and the hero transition state, `ReturnToMainMenu` again; (3) at escalateMs `DoEmergencyQuit`; (4) at 1.8*escalateMs `GameManager.LoadScene("Menu_Title")`. The result has `before` diagnostics, `steps`, `stage`. Not verified in game yet. |
| `input` | `timeline=[{action, atMs=0, pressMs=100}]`, `wait=true`, `clear=false`; shorthand `action`, `pressMs` | Actions are `HeroActions` names (`jump`, `attack`, `dash`, `left`, `right`, `up`, `down`, `cast`, `quickCast`, `superDash`, `dreamNail`, `taunt`, `quickMap`, `openInventory`, `pause`, `menuSubmit`, `menuCancel`, ...) plus aliases (`nail`, `bind`, `harpoon`, `needolin`, ...). `input/actions` lists them. Keep `pressMs` ≥ 50. |
| `input/clear` | | Release everything. |
| `entities` | `includeInactive=false`, `includeDead=true`, `name?` (a name equal to an object's name, ignoring `(Clone)`, selects ONLY those objects: boss `Splinter Queen` does not return its Spikes; otherwise substring), `exact=false` (force whole-name), `details=false` (adds `components`, `fsms`, `parent`, `baseName` without `(1)`/`(Clone)`) | Every `HealthManager` in loaded scenes: `instanceId` (per process), `name`, `path` (hierarchy path, comparable across instances), `scene`, `active`, `position`, `hp`, `initHp`, `isDead`, `invincible`, `enemyType`, `isBossGuess`, and when SSMP syncs it: `ssmpId`, `ssmpRole` (`host`/`client` object), `ssmpType`. Also `isSceneHost`. Dead entities are listed even when deactivated (`includeDead`); entities seen earlier in this scene whose objects were destroyed since (typically killed) are reported in `destroyed` (last known state, `destroyed: true`). Every entry has `live`: true for the copy simulated/shown on this player (the clone on a client, the original on the scene host), false for the stale deactivated twin that shares its `ssmpId`; take `live=true` when looking an entity up by ssmpId or name (the CLI path language and `EntityPick` do). |
| `entities/damage` | target: `instanceId \| ssmpId \| path \| name`; `amount=1`, `attackType=Nail`, `method=hit\|takeDamage\|extra`, `direction=0`, `fromHero=true`, `ignoreInvulnerable=false` | `hit` = `HealthManager.Hit(HitInstance)` with the local hero as source (SSMP treats that as a local hit it synchronises). Returns `hpBefore`, `hpAfter`, `isDead`. |
| `save/load` | `slot` (1-4; 5..8 = [hidden test slots](#hidden-test-slots-5-to-8-five-to-eight-games)), `via=ui\|gm`, `wait=true`, `skipIfInGame=false`, `ensureMultiplayer=true`, `allowDefaultSaves=false` | From the main menu: `UIManager.UIContinueGame(slot)` (or `GameManager.LoadGameFromUI(slot)`), waits for gameplay. **Save protection:** refused with `default_saves_protected` unless SSMP's multiplayer save folder is active. With `ensureMultiplayer` (default) it first opens SSMP's multiplayer menu (the swap handler) and waits up to 15 s for `saveFolder=multiplayer` (not verified in game; if SSMP shows its one-time import prompt run `open-multiplayer` first). |
| `menu/main` | `save=true`, `wait=true` | `GameManager.ReturnToMainMenu`. While the default save folder is active the save is **suppressed** (`save:false`, result `saveSuppressed`), the plugin logs `default_save_loaded` (error log + event). Same for `game/force-menu save=true`. One return at a time: a call that finds a return already running (SSMP's own, or the one a concurrent `menu/main` / `game/force-menu` just started) joins it instead of starting a second one: with `wait=true` it waits up to 30 s for the main menu and reports `skippedDuplicate`, `joinedReturn`, `reachedMenu` (no call is skipped without a return happening). The "in flight" mark (`status` `game.menuReturn`: `lastStage`, `ageSec`, `inFlight`, `clearedBy`) is cleared as soon as Menu_Title is reached or a new game session starts (the state leaves `MAIN_MENU`), and when the game sits in settled gameplay for 8 s; the harness' own return no longer leaves a 30-45 s stale mark behind (session 22, V7). |
| `scene/map` | `format=json\|grid`, `radius=30`, `around=[x,y]`, `include=[...]`, `simplify=0.25`, grid: `cell=1`, `width=40`, `height=20`, `rle=false`; `full=true`, `scale=auto`, `standable=true` | See *Driving without screenshots*. `full`: the whole room (scene bounds) at `scale` units per cell (auto: ≤ 160 columns), RLE on by default, `gridText` with a ruler every 10 units (x labels on top, y labels left), gates numbered `0`-`9` and enemies lettered `a`-`z` in the grid and listed in `marks` with exact coordinates (and ssmpId), benches, the hero, and `standable` floor segments `{x1, x2, y}` with 2.5 units of headroom. |
| `hero/goto` | `x` \| `dx` \| `gate`, `y?`, `tolerance=0.5`, `allowJump=true`, `failIfNotReached=true` | Greedy walker; see *Driving without screenshots*. Set `timeoutMs` on the call (e.g. 45000). Fails at once with code `hero_died` if the hero dies. When a climb gives up, the climb report has `terrain` (a 12x10 probe grid around the wall, `ceilingAboveTop`, `runUpCeilingY`, `advice`: e.g. "drop down and go around") and, with `hasDash`, a `dashAttempt` (run-up jump, double jump, dash near the apex). |
| `game/quit` | | Acknowledges, then (once the result is delivered, max ~3 s) logs a `state` event `quit_requested`, waits (max 2 s) until the daemon has it, sends `goodbye` and calls `Application.Quit()`. |
| `ui/list` | `all=false`, `filter?` | Visible, interactable UI elements that have text: Unity `Selectable`s (Buttons, the game's MenuButtons, Toggles, ...) and anything with an `EventTrigger` reacting to click/submit (SSMP's own buttons and its "Start Multiplayer" entry). Each: `index`, `text` (all texts below it, `" \| "`-joined), `kind`, `path`, `screen` (pixel centre), `label` (leftmost non-clickable text in the same row, up to four parent levels up, e.g. `"Damage dealt"` for the difficulty panel's `<`/`>`), `value` (the nearest other text in the row, e.g. the stepper's `"100%"`) and `row` (all row texts, e.g. `"Damage dealt \| 100%"`). `all=true` includes hidden/disabled ones (`visible:false`/`interactable:false`). |
| `ui/wait` | `stableMs=400`, `anyText?` (array of substrings), `text?` | Waits until the set of visible clickable elements is unchanged for `stableMs` (and one matching `anyText`/`text` is present); returns the list. Use after opening menus whose content loads asynchronously. |
| `ui/click` | `text`, `label?`, `exact=false`, `index?` | `label` restricts to elements whose row label / row text contains it (e.g. `{"label":"Damage dealt","text":">"}` for a stepper). Case-insensitive substring match (a single whole-text match wins), or `exact`. Sends pointer enter/down/up/click/exit through `ExecuteEvents` (SSMP's `ButtonComponent` fires on pointer-up while hovered; Unity Buttons on click); falls back to `Button.onClick` / submit. `not_found` and `ambiguous` errors list the candidates in `error.details.candidates`. |
| `time` | `scale?` (0.05–10) | Gets/sets `TimeManager.DebugTimeScale`. Speeds up waits; may affect SSMP timing, use with care. |
| `events` | `limit=500`, `since?`, `kind?`, `contains?` | The plugin's local ring buffer (everything, regardless of push policy). Without `since`: the newest `limit` matching events (tail); with `since`: the `limit` events after it (page on with `lastSeq`). Always ascending; `truncated` says whether more matched. |
| `playerdata/get` | `names?` (exact), `match?` (regex, case-insensitive), `type?` (`bool`\|`int`\|`float`\|`string`) | PlayerData public fields (the game's own storage; `GetBool`/`GetInt` read the same fields): `values {name: value}`, lists/complex values summarised (`TypeName (count 3)` for collections). Without names/match: all simple fields. E.g. `{"match": "^defeated\|Defeated", "type": "bool"}`. Diff mode: `{"diff": "snapshot"}` stores all simple fields (`snapshot` name, default `default`); later `{"diff": "changes"}` returns `changes {name: {before, after}}` (match/type filter apply), e.g. to see which flags a boss fight sets. |
| `playerdata/set` | `values {name: value}`, `allowDefaultSaves=false` | In memory only via `SetBool`/`SetInt`/`SetFloat`/`SetString`, enum fields such as `mapZone` by name or number (all checked first, all or nothing); the game saves it normally. **Refused unless SSMP's separate multiplayer save folder is active** (`separateSaves` and `saveFolder=multiplayer`); `allowDefaultSaves=true` overrides that and is **dangerous** (the change lands in the user's normal save slot on the next save). Returns before/after. |
| `scenedata/get` | `scene?` (default current, `*` all), `match?` (regex on the id), `id?` (exact; adds `result.value`: the live value of the loaded `PersistentBoolItem`/`PersistentIntItem` (`GetCurrentValue`; SceneData is only written when the item saves) if one is loaded, else the SceneData value; also `liveValue`, `storedValue`, `valueSource`), `type?` (`bool`\|`int`), `diff?` | Diff mode as for `playerdata/get` (snapshot over all scenes; scene/match/type filter the changes, keys `scene\|id\|type`). `SceneData.instance.PersistentBools`/`PersistentInts` items (`PersistentBoolItem` etc. state per scene, e.g. boss arena gates): `scene`, `id`, `type`, `value`, `semiPersistent`, `mutator`. |
| `fsm/list` | target `ssmpId` \| `path` \| `name` \| `instanceId` (the object's and its children's FSMs) or `match` (regex on object paths, all FSMs in loaded scenes, e.g. `"Battle Scene\|Boss Scene"`); `fsm?`, `states=false`, `includeInactive=true`, `snapshot?`, `compareTo?` | PlayMakerFSMs: `path`, `active`, `enabled`, `fsmName`, `activeState`, `transitions` of the active state (`EVENT -> State`), `globalEvents`, `states` (all names); plus `lines` (one line per FSM, print-friendly). `snapshot=NAME` remembers the active states; `compareTo=NAME` adds `changed` (`path [fsm]: Old -> New`) and `changedCount`. |
| `fsm/send` | target as above, `fsm` (needed if several), `event` \| `state` | `PlayMakerFSM.SendEvent(event)` (acts only if the active state or a global transition handles it) or `SetState(state)`; returns the state before and one frame after (`changed`). |
| `fsm/full-snapshot` | `name`, `scene?` | Remembers state and all variables of every FSM of the scene (used by `boss-start`). |
| `fsm/restore` | `snapshot`, `scene?`, `match?`, `dryRun=false` | Lists every FSM state/variable that differs from the snapshot and puts back those whose path matches `match` (variables, then `SetState`); `fsm/undo` reverts. |
| `playerdata/restore` / `scenedata/restore` | `snapshot`, `ignore?` (PlayerData noise by default, including `respawn*` and `mapZone`; `boss-restore` puts the respawn point back from the originals journal), `match?`, `scene?`, `dryRun=false` | Sets everything that differs from a `diff=snapshot` back (through the set commands, so `playerdata/undo` reverts it). |
| `fsm/dump` | target as above, `fsm?`, `states?` (names) | Structure of the FSMs: per state transitions and actions (type, enabled, public field values, FsmVar/variable names) plus variables; max 2000 actions (`truncated`). |
| `fsm/vars` | target as above, `fsm?` | FSM variables: `bools`, `ints`, `floats`, `strings`. |
| `scenedata/set` | `scene?`, `values {id: bool\|int}`, `allowDefaultSaves=false` | Same safety rule. Updates the item or creates it (`SetValue`). Scene objects read these on load: reload the scene to see the effect. `live=true`: loaded items with the same id are reset too (value override, FSM variable, BattleScene `completed`); result `live`. |
| `playerdata/undo` | `snapshot=NAME` \| `all=true`, `dryRun=false`, `allowDefaultSaves=false` | Every `playerdata/set` and `scenedata/set` of this game session records the old value in an undo log; a `diff: snapshot` (or `undo/mark {name}`) marks the log. Reverts newest first everything since the mark (or all); SceneData items the harness created are removed. Without args: lists the log and marks. Same save-folder rule as `set`. Returns `reverted`, `lines`. |
| `undo/mark` | `name` | Marks the undo log without taking a diff snapshot. |
| `scenedata/list-candidates` | `scene?`, `match?` | Every `PersistentBoolItem`/`PersistentIntItem` in the loaded scene(s): `id`, `scene`, `type`, current and stored value, owner `path`, `position`, `active`, owner (and parent) component types such as `Breakable`, `Lever`, `CollectableItemPickup`, FSM names; `lines` for printing. For picking `world-sync-check` keys and positions. `activation`=`hit`\|`song`\|null (+ `songReason`): pick `hit` ones for `world-sync-check` hit actions. |
| `log` | `message` | Writes `[MARK] <message>` to the BepInEx log (and thus the event stream). |
| `ui/label` | `title`, `description`, `phase`, `role`, `progress`, `eta`, `toast`, `visible`, `clear` | In-game status overlay (merge-set; see "Status overlay"). |
| `visual/record`, `visual/read`, `visual/view` | see "Visual sync check" | Samples of what the game draws, for `harness visual-check`. |
| `screen/record`, `screen/read` | see "Screen clips" | What is really on screen, for `harness clip`. |
| `screenshot` | `format=jpg\|png`, `quality=60`, `maxWidth=640`, `hideOverlay=true` | `ScreenCapture.CaptureScreenshotAsTexture` at end of frame; base64 in `result.data`. |
| `scenes/list` | `includeExcluded=true` | Scene names the game knows (build settings + the map's GameMapScene objects), `excluded` for menus/cutscenes/memories/boss rush. |
| `ssmp/status` | | `present`, `version`, `initialized`, `connected`, `isSceneHost`, `username`, `playerCount`, `hostingServer`, `fullSyncSetting`, `multiplayerMenuOpen`, `saveFolder` (`multiplayer`/`default`, SSMP's separate save folder), `saveDir`, `separateSaves`, `importPrompted`. |
| `ssmp/players` | | Remote players: `id`, `username`, `isInLocalScene`, `team`, `skinId`, `crest`, `position` (when in the local scene). |
| `ssmp/command` | `text` | Submits a chat line exactly like SSMP's chat box (client commands such as `/difficulty` and `/enemyhp` run locally, everything else goes to the server, where server commands such as `/tp` and `/set` run). |
| `ssmp/open-menu` | `wait=true` | Main menu only: opens SSMP's multiplayer menu with the same handler as its "Start Multiplayer" button (switches to the multiplayer save folder, may show the import dialog). |
| `ssmp/close-menu` | | Leaves the multiplayer menu like pressing Pause in it (back to the main menu and the default save folder). |
| `ssmp/connect` | `address`, `port=26960`, `username`, `transport=Udp`, `path=ui\|direct`, `slot?`, `newGame=false`, `wait=true`, `skipIfConnected=true` | `path=ui` (default): SSMP's Connect-button handler (`UiManager.OnConnectRequested`: save folder gating, refused outside the main menu while separate saves are on). `direct`: raises the connect event without the gating (old behaviour). If SSMP then shows its slot selection (no full sync), picks `slot`. The username is also persisted for this instance the way SSMP's own Connect/Host buttons do (`ModSettings.Username` + `Save()`, and the menu's username field), so a copy no longer keeps the default settings' name for later menu-only actions (same for `ssmp/host`). |
| `ssmp/host` | `port=26960`, `username`, `slot`, `fullSync?`, `transport=Udp`, `path=ui\|direct`, `wait=true`, `skipIfConnected=true` | `path=ui` (default, main menu only): SSMP's Host-button handler (`UiManager.OnStartHostRequested`: save folder gating, SSMP's slot selection, then server start + connect), the harness picks `slot` once the slot screen shows; SSMP itself hides its menu. Best after `ssmp/open-menu` (the `host` flow does both). `direct`: loads `slot` via `UIContinueGame` at the main menu and raises the host/connect events directly (old behaviour, also works in-game, bypasses SSMP's menu and save-folder handling, so its menu may stay drawn). |
| `ssmp/disconnect` | `stopServer=true` | Mirrors SSMP's own return-to-menu path: raises `RequestClientDisconnectEvent` and, with `stopServer`, `RequestServerStopHostEvent` (stops the in-game server, as leaving via the pause menu does). `stopServer=false` only disconnects the client and leaves a hosted server running. Returns `wasConnected`, `wasHosting`. |

SSMP commands fail with `ssmp_not_present` if SSMP is not installed, `ssmp_not_initialized` before SSMP's first
main menu, and `ssmp_api_changed` if an SSMP internal the bridge relies on has moved.

## Events

Each game instance keeps a ring buffer (default 20 000) of events and pushes a subset to the daemon, which stores
them with a global `seq` and `source` (instance name, `ssmp-server`, or `harness`).

| `kind` | Origin | Fields |
| --- | --- | --- |
| `ssmp-test` | Any BepInEx log line containing `[SSMP-TEST] ` followed by JSON (the marker may be preceded by a prefix such as SSMP's `[ClassName] `) | `data` (the parsed JSON), `name` (= `data.event`, or `data.name`/`data.type`), `message`, `level`, `logSource` |
| `ssmp-test-invalid` | Marker present but JSON unparsable | `message`, `parseError` |
| `chat` | SSMP's Debug log line `[ChatLine] <text>` (every chat box line, command replies included). Debug logs are not pushed to the daemon, chat lines always are | `name` = `chat_line`, `data.text` |
| `log` | Other log lines | `message`, `level`, `logSource`, `harness` (true for the plugin's own lines) |
| `state` | Plugin state detection (every 0.25 s) or the SSMPServer wrapper | `name` = `game.state`, `scene.changed`, `hero.died`, `ssmp.connected`, `ssmp.disconnected`, `ssmp.sceneHost`, `harness.connected`, `ssmp-server.started`, `ssmp-server.exited`; `data` |
| `harness` | Daemon / plugin | `instance.connected` (`replacedProcesses` when it replaced stale sessions), `instance.disconnected` (`reason`, e.g. `goodbye (quit)`); from the plugin: `repeats_suppressed` (see below), `damage_prevented` (god mode) |
| `crash_report` | Plugin, once at startup (`Events.ReportCrashes`, default on) | `name` `crash_found` or `previous_logs`; `data.crashes`: new Unity crash folders `Crash_*` under `%TEMP%`/`%TMP%`/`%LOCALAPPDATA%\Temp` `\Team Cherry\Hollow Knight Silksong\Crashes` newer than the last report (state file `BepInEx/config/ssmp-test-harness.crashstate`; first run: last two days), with `error.log` and file list; `data.logs`: `Player-prev.log`, `Player.log` and other instances' BepInEx `LogOutput*.log`, each with path, modified time, size, `errors` (error/exception lines among the last 300) and `tail` (last 60), and a `note` (previous session / current / other instance: two instances on one PC share these paths, so check the timestamps). The daemon saves each as `<report dir>/crashes/<ts>-<instance>-<name>.json`; `harness crashes` lists them, `harness crashes latest\|FILE` prints one. |
| `input`, `echo` | SSMPServer wrapper | console input sent / keystroke echo |

Events also carry `processId` (the game process that sent them), `sourceSeq` and `sourceTime` (the plugin's own numbering and clock) and `receivedAt`.
Queries by instance name (`harness events --source`, `GET /api/events?source=`, scenario `waitEvent`) return only
events of that instance's **current** process, so history from earlier processes that used the same name does not
mix in; `--all-processes` / `allProcesses=true` includes it, `processId=` selects one. Results are in daemon
receive order (`seq`); `harness events` prints `#seq source/processId kind name {...}` (`--json` for raw lines).
`ssmp-test`, `state` and harness lines are always pushed; other log lines according to `Events.PushLogs`.

**SSMP Debug lines on demand (`events/debug-log`).** SSMP writes a lot at Debug level (for example `Tool 'Straight Pin' FSM path (...) => N spawn(s)`); those lines are in the plugin's local buffer but, with the default `Events.PushLogs = Warnings`, never reach the daemon. `events/debug-log {"match": "Tool '.*' FSM path"}` forwards the Debug lines of the log source `SSMP` whose text matches the regex (case-insensitive; a glob with `*` / `?` is accepted) as `kind log`, `level Debug`, `debugMatch true`, exempt from the repeat collapsing. Read them with `harness events --kind log` / the plugin `events` command (`kind log`, `contains`). Optional args: `source` (regex on the BepInEx log source, default `^SSMP`), `anyLevel true` (also Info and above). `{"off": true}` switches it off, no args shows the state (`enabled`, `match`, `forwarded`, `capped`). It is OFF by default and per process (a restart resets it); `Events.DebugLogMatch` in the BepInEx config or the environment variable `SSMP_HARNESS_DEBUG_LOG` start the game with a regex. At most 200 lines per second are forwarded, the rest is counted in `capped`. Example: `harness call pc-a-4 events/debug-log '{"match":"FSM path"}'`, trigger the tool, `harness events --source pc-a-3 --kind log`.
After a reconnect the plugin resends what the daemon has not seen yet (deduplicated by the daemon).
`harness events` and `GET /api/events` without `since` return the **newest** `limit` events (ascending; `--follow`
continues from there); `since=N` pages forward from `N` (`since=0`: the oldest kept).

Repeat limiter: the plugin forwards at most 10 `log`/`chat` events with the same kind, name and message (digits
ignored) per 2 s; the rest are counted and summarised as one `harness` event `repeats_suppressed`
(`message`: `<sample> ×N`). `ssmp-test` and `state` events are never limited. A batch the daemon rejects (400/413/500)
is retried in smaller batches; a single event that still fails is dropped and counted. `status.harness` reports
`eventsForwarded`, `eventsSuppressed`, `eventsDropped`, `suppressingNow`.

The SSMP fork documents its events in `docs/test-events.md` (e.g. `difficulty_set`, `difficulty_applied`,
`difficulty_synced`, `damage_taken`, `damage_dealt`, `teleport_request`, `teleport_refused`, `teleport_started`,
`teleport`, `boss_status`, `health_scaled`, `health_scale_state`, `health_fsm_scaled`). Scenarios match on any of them generically, e.g.
`"match": {"kind": "ssmp-test", "name": "damage_taken", "data.applied": 1}`.

## Scenario format

JSON with `//` comments and trailing commas allowed.

```jsonc
{
  "name": "ssmp-teleport",
  "description": "...",
  "instances": { "host": "pc-a", "client": "pc-a-2" },   // role -> instance name; override with --instance role=name
  "vars": { "hostUsername": "Host", "tolerance": 3 },          // override with --var key=value
  "timeoutMs": 600000,                                     // whole scenario (teardown gets its own 3 min)
  "defaults": { "callTimeoutMs": 30000, "waitTimeoutMs": 60000, "pollIntervalMs": 500 },
  "setup":    [ /* steps */ ],
  "steps":    [ /* steps */ ],
  "teardown": [ /* steps; always run; failures are reported but do not change the verdict */ ]
}
```

### Steps

Common fields: `do` (type), `id` (referenceable by `since`), `name` (label), `if` (run only if truthy),
`skip` (skip if truthy), `continueOnFailure` (failure is not fatal), `keepGoing` (failure fails the run, but the following steps still run, e.g. cleanup), `optional` (a failed check is reported as skipped and its `saveAs`
cleared, e.g. "wait 3 s for a dialog that may not appear"), `saveAs` (store the step's result in the context),
`timeoutMs`, `print` (a path into the step's result, e.g. `"result"`, printed under the step line; a grid map
result is rendered as text, a flat object as `name = value` lines, an array of strings as lines). A step entry `{"include": "common/bringup.json"}` is replaced by the steps of that file (array, or
object with `steps`), resolved relative to the including file.

| `do` | Fields | Passes when / saves |
| --- | --- | --- |
| `waitInstances` | `on?` (roles, default all), `timeoutMs=120000` | all instances connected / instance list |
| `call` | `on` (role, instance name, or array), `command`, `args`, `expect` (assertions), `allowError` | command ok (unless `allowError`) and expectations hold. Saves the response `{ok, result, error, ...}`; with an `on` array: `{role: response}` |
| `set` | `value`, `saveAs` | Stores the (interpolated) value under `saveAs`; with `if` to choose, e.g., which instance acts at runtime. |
| `waitFor` | `on`, `command`, `args`, `until` (assertions), `timeoutMs`, `intervalMs`, `meanwhile` | polls until all `until` assertions hold. Multi-target subject is `{role: response}`. `meanwhile`: `[{when, command, args?, on?, timeoutMs?, name?, maxRuns?}]`; after each failed poll the first entry whose `when` (assertion or array, against the poll result) holds is run (e.g. skip a cutscene); an entry that ran `maxRuns` times is skipped, so a later entry acts as fallback; actions taken (with their results) are listed in the result's `meanwhile`. With `command: "status"`, a poll showing `hero.dead` fails the step at once ("hero died"; `allowDead: true` keeps waiting). `stable: [paths]`: those values must also be unchanged since the previous poll. `quiet: {on, match, where?, ms=1500}`: also no matching event from `on` (role/instance or list) in the last `ms` (e.g. wait for SSMP's health rescaling to settle) |
| `waitEvent` | `on` (role / instance / `ssmp-server` / `*`), `match`, `where`, `since`, `count=1`, `timeoutMs` | a matching event arrives. Saves the event (or array if `count` > 1) |
| `expectNoEvent` | `on`, `match`, `where`, `since`, `withinMs=5000` | no matching event within the window |
| `assert` | `that` (assertions against the context) | all hold |
| `sleep` | `ms` | |
| `ssmpServer` | `action=start\|stop\|input\|status`, `args` (start: `port`, `path`, `fullSync`, ...), `line` (input) | start fails if the server is not ready |
| `screenshot` | `on`, `args`, `label` | writes files next to the report (`screenshots/`) |
| `log` | `message` | prints a line |

`match` is shorthand for equality assertions: `{"data.player": "Client"}`. `where` is a list of full
assertions. `since` picks where the event search starts: `prev` (default: start of the previous step, so an event
caused by the preceding `call` is found even if it arrived before the wait began), `start` (scenario start), `now`,
or the `id` of an earlier step.

`if`/`skip` take a value (interpolated, then truthy), an assertion object evaluated against the context
(`{"path": "st.result.game.gameState", "op": "ne", "value": "MAIN_MENU"}`), an array of assertions (all must
hold), or `{"all": [...]}` / `{"any": [...]}` of those.

Includes: `{"include": "common/bringup.json"}` (path relative to the including file) or `{"include": "flow:NAME"}`
(the flows directory). An included object may declare `params` (load-time parameters, written `${param.NAME}`,
set by the include's `"with": {...}`; defaults usually point at runtime vars, e.g. `"slot": "${slot}"`) and
`vars` (runtime var defaults, merged into the scenario unless it sets them; a default may reference other vars, e.g. `"key2": "${key}"`). `${param._}` is a unique prefix per
include for ids and `saveAs` names. `if`, `skip` and `continueOnFailure` on the include entry apply to every
included step (combined with the step's own). `harness validate FILE --expand` shows the result.

Scenario option `screenshotOnFailure` (default `true`; `--no-screenshots` on the command line): when a setup or
main step fails, each instance the step targeted (or all roles) is captured (640 px, jpg) into `screenshots/` next
to the report; paths go into the step's `screenshots` field and one stdout line. `waitInstances` accepts
`"absent": true` to wait until instances are gone.

### Assertions

`{ "path": "result.hero.health", "op": "eq", "value": 5 }` evaluated against the step's subject (response or
event). Alternatives: `{"left": "${a.b}", "op": "gt", "right": "${c.d}"}` (both interpolated), or
`{"path": "client.result.hp", "valuePath": "host.result.hp"}` to compare two values of the same subject (e.g. two
instances in one `waitFor`). Optional `tolerance`, `message`.

Ops: `eq` (default), `ne`, `gt`, `gte`, `lt`, `lte` (numbers, numeric strings compare numerically), `approx`
(numbers within `tolerance`, default 0.01; objects with `x`/`y` within Euclidean distance `tolerance`), `exists`,
`notExists`, `contains`, `notContains` (substring, case-insensitive; array element; object key), `matches`
(regex), `in` (value in array), `truthy`, `falsy`, `sameItems`.

`sameItems`: path and value/valuePath are arrays of objects matched by `key` (items without it are ignored) with
equal `fields`, e.g. `{"path": "host.result.entities", "op": "sameItems", "valuePath": "client.result.entities",
"key": "ssmpId", "fields": ["hp"]}`; the actual value lists the differences (`ssmpId=9 only on the left`,
`ssmpId=7: hp 30 vs 29`). Combinators: `{"any": [assertions]}`, `{"all": [...]}` (optional `message`).

### Paths

`a.b.c`, `a[0]`, `a[-1]`, `a[?key=value]` (first element whose `key` - may be dotted - equals `value`),
`a[?key~=sub]` (contains, case-insensitive), `a[?key!=value]`, `a[??key=value]` (all matches, array),
`a.length`, `['odd key']`.

### Interpolation

`${path}` in any string is resolved against the context: vars (also under `vars.`), saved step results (by
`saveAs` name), `instances.<role>`, `run.id`, `run.startedAt`, and `env.NAME`. A string that is exactly one
reference is replaced by the typed JSON value; otherwise references are spliced in as text. References nest:
`${host.result.entities[?ssmpId=${hit.result.target.ssmpId}].hp}`.
`${=EXPR}` evaluates arithmetic after the inner references are resolved: `+ - * / %`, parentheses, unary minus,
`round(x[, digits])` (half away from zero), `floor`, `ceil`, `abs`, `min`, `max`, `if(c, a, b)` (a if c ≠ 0); integral results are integers, e.g.
`${=round(${d.data.oldHp} / ${d.data.oldFactor} * ${d.data.factor})}` or `"ms": "${=${waitMs}}"` (a number from a string var).

### Report

`<report dir>/<scenario>-<timestamp>.json`: `scenario`, `result` (`passed`/`failed`/`error`), `durationMs`,
`instances`, `counts`, `steps[]` (`phase`, `name`, `do`, `status`, `durationMs`, `message`, `failures[]` with
`assertion` and `actual`, `detail` = response or event, long strings such as screenshots truncated) and every
event received from all sources during the run.

### Example scenarios

| File | What it checks | Notes |
| --- | --- | --- |
| `nav-smoke.json` | `enter-game` (loads `slot` from the main menu if needed), load Bone_04 via left1, print the grid map, JSON map, `hero/goto dx=20`, leave through `exitGate` (default left1) and assert the scene change | One instance in game; no SSMP needed. |
| `smoke.json` | Harness basics on one instance: log capture round trip, input moves/jumps the hero, entities, screenshot | No SSMP needed. |
| `difficulty.json` | Client runs `/difficulty assist` on itself → `difficulty_set` (`source: command`) + `difficulty_applied` (client), `difficulty_synced` (server: host log or SSMPServer); 2-mask hit → `damage_taken` raw 2 / applied 1; spikes absorbed by hazard protection; host's `/difficulty <client> normal` changes nothing (read-only view); `/difficulty reset` → no `damage_taken` | Profiles are client-owned and persisted in the client's `modsettings.json`; setup and teardown reset them. |
| `teleport.json` | Host (admin) runs `/set allowteleport true`, non-admin client `/tp <host>` → `teleport_request`, `teleport` ok; same scene and positions within `tolerance`; with teleport off → `teleport_refused` | Set `clientScene`/`clientGate` for a cross-scene teleport. |
| `enemy-health-scaling.json` | Two players in a scene → host logs `health_scaled` (players 2, factor 1.5 for normal enemies); `/enemyhp` → `health_scale_state` on both; synced HP equal on both instances; client leaves → scaled back to factor 1 | Needs synced enemies in the scene (`testScene`/`testGate`). |
| `entity-sync.json` | Host damages a synced enemy → client shows the same HP; killing it removes/deactivates it on the client | Needs synced enemies; `enemyName` to pick one. |

All SSMP scenarios include `common/bringup.json`, which uses the `host` and `join` flows (host hosts SSMP in-game
with full sync on `hostSlot` through SSMP's multiplayer menu; client joins `connectAddress` with `clientSlot`;
instances already in such a session are left alone; it ends with `check-pair`, so a join that kicked the host fails
the bring-up; `importAnswer` answers SSMP's one-time save import prompt; or
`--var standalone=true --var connectAddress=<linux box>` to have both join the standalone SSMPServer) and the entity scenarios include `common/same-scene.json`. Default usernames are `Host` and
`Client`; the host is authorized on its own in-game server, so admin commands (`/set`) are issued from the host.
With a standalone server the bring-up authorizes the host from the server console. Difficulty is client-owned:
`/difficulty ...` is run on the instance whose profile is under test.

## Agent protocol (`/agent`, for reference)

All requests carry `X-Harness-Token`.

| Request | Body | Response |
| --- | --- | --- |
| `POST /agent/hello` | `{instance, processId, lastLocalEventSeq, harnessVersion, gameVersion, ssmpPresent, ...}` | `{session, instance (possibly renamed), lastEventSeq}` |
| `GET /agent/poll?session=S&wait=25` | | `{commands:[{id, command, args, timeoutMs}]}` (empty after `wait` s) |
| `POST /agent/result?session=S` | `{results:[{id, ok, result \| error, durationMs}]}` | `{ok:true}` |
| `POST /agent/events?session=S` | `{events:[...], upToSeq}` | `{lastEventSeq}` |
| `POST /agent/goodbye?session=S` | `{processId, reason}` | `{ok, known}`; the session is dropped at once (sent on `Application.quitting` and by `game/quit`) |

401 = bad token; 404 = unknown or expired session (no poll for 60 s), the plugin then says hello again.

Instance names: a hello for a name that another process already uses **replaces** that session when it is stale
(no open poll for 5 s, or not seen for 55 s; i.e. a crashed or restarted game that never said goodbye) or comes
from the same machine (a restarted game whose old long-poll is still open). Only a genuinely concurrent live
process on another machine gets a `-2` suffix. To stop two live instances on one PC from evicting each other
(when both use the same name), a process that was evicted while alive gets the suffixed name on its next hello;
give same-PC instances distinct names (`--harness-instance=`) anyway.

Deterministic names with SSMP instance slots: SSMP logs `[SSMP-TEST] {"event":"ssmp_instance","slot":n,...}` at
startup (each game process on a PC gets its own slot). When the daemon receives it, the session is named
`<name>` for slot 0 and `<name>-<slot+1>` for slot n (e.g. `pc-a`, `pc-a-2`), whatever order the processes
connected in; a live session holding that name without the same slot is moved aside first, and slot-backed live
sessions are never evicted by the same-machine rule. If a newer process announces a slot that a live-looking
session still holds (a killed game whose long-poll has not timed out yet), the newer process wins: SSMP gives a slot
to one running game at a time (`instance.slotConflict` event, `resolution`); the superseded process cannot take it
back for 2 minutes. Renames are logged as `instance.renamed` events, shown as
`ssmpSlot` in `/api/instances`, and passed to the plugin in the poll response (its `status` shows the new name).
Without the event the fallback above applies. The plugin retries with exponential backoff (1 s to 30 s).

## Save protection (single-player saves)

Every command that can load, start, save or write a save (`save/load`, `menu/main` and `game/force-menu` with save, `ssmp/host path=direct` / the slot pick of `ssmp/host`/`ssmp/connect`, `playerdata/set|restore|undo`, `scenedata/set|restore|undo`, and every mutating `reflect/*`, `go/set-active`, `component/enable`, `fsm/send|set-state|set-var|restore`) is **refused with `default_saves_protected`** unless SSMP reports `saves=multiplayer` (`SeparateMultiplayerSaves` on and `MultiplayerSaveLocation.IsMultiplayerActive`). If a game runs from the default folder anyway, the plugin logs `default_save_loaded` loudly and `menu/main`/`game/force-menu` leave WITHOUT saving.
Override: arg `allowDefaultSaves=true` **and** the daemon started with `HARNESS_ALLOW_DEFAULT_SAVES=1` (default off; the daemon strips the arg from every command otherwise, and prints a red warning at startup when enabled). The plugin itself also ignores the arg unless the GAME process has `HARNESS_ALLOW_DEFAULT_SAVES=1` in its environment.
**Command-level enforcement (session 16).** The dispatcher runs `SaveGuard.Central` before ANY handler: `save/load` (any `via`), `ssmp/host`, `ssmp/connect`, `playerdata/set|restore|undo`, `scenedata/set|restore` need the folder to be STABLY multiplayer: flag `multiplayer` AND the active save dir is the multiplayer dir AND SSMP still wants it (`wantMultiplayer`; SSMP swaps back to the default folder asynchronously whenever its multiplayer flow ends, e.g. when the multiplayer menu is closed). `save/load` re-checks after two more frames and right before the load call. At the main menu `ui/click` on slot/continue/new game/clear/restore buttons (or by index only) and raw `input` are refused the same way. Flows `host`, `join`, `own-save-join-check`, `enter-game` include `assert-saves-multiplayer` first. Logic and selftests: `Shared/SaveGuardPolicy.cs`.
Watchdog and stop: the daemon re-hashes the default folder against the save-integrity baseline (created from the current files if there is none) when a game starts, before its first command that is not harmless, before a quit, after a disconnect and every 30 s; the CLI re-checks at every flow end. A change to a save file (`user*.dat`, `.bak*`, versioned copies, randomizer copies, `Restore_Points*/`, `Randomizer_*/`; not `shared.dat*`, `modsettings*.json`, `steam_autocloud.vdf` or `Modded/`) raises a persistent **save alert** (`<report dir>/save-alert.json`): flows, `run`, `session` and every command not on the harmless list (`SaveFilePolicy.Harmless`) are refused with exit code 7, and a running flow stops at its next step. Reads and `to-main-menu` stay allowed. If the change is expected (you restored a slot by hand or played single-player between sessions), acknowledge it: `harness saves ack --reason "..."` records who/when/why (`save-acks.log`) and takes the current files as the new baseline (needs a running game on that PC). `harness saves status` shows the alert.

Backup: before the first command of a game process that is not harmless, the plugin copies the default folder's save files to `%LOCALAPPDATA%\ssmp-harness\default-save-backups\<utc>` (only if they differ from the newest copy; 10 kept; sha256 verified). It only reads the save folder; if the backup fails those commands are refused (`default_backup_failed`). `harness saves backups` lists the copies. There is deliberately no restore command: copy the files back by hand.
`boss-defeat-shared restoreAfter=true` (default) puts `blackThreadWorld` and the defeated flag back to the `boss-start` snapshot on both players (in memory; server world data via `boss-restore defeatedFlag=...`).
The restore is memory only (`playerdata/restore`: PlayerData in RAM plus the undo log); it never writes a save file and does not touch the server's world data. Because it resets the defeated flag in memory, **use `restoreAfter=false` for persistence tests** ("shared kill persists" after rejoin, server world data, save checks): otherwise the flag is already false again when you check it. Use the default only when the instance must stay re-fightable.


## Security notes

* The plugin is disabled by default and idles without a server URL and token.
* The token is compared in constant time; the daemon never binds to non-loopback addresses unless you pass
  `--listen` explicitly. Only expose `/agent/` through nginx.
* `General.AllowCheats = false` restricts the plugin to observation, input and SSMP commands.

## Known limitations and unverified parts

Verified in game: HTTPS through nginx with UnityWebRequest, `status`, `screenshot`, events, input injection
while unfocused, `ssmp/command`, `ssmp/host` (direct and ui paths), `menu/main`, `ssmp/disconnect`, same-name
reconnect keeping the name, `ui/list` + `ui/click` on SSMP buttons, `entities`, `entities/damage`, `hero/damage`
(incl. hazard SPIKES), `scene/load` Bone_04/left1, flows open-multiplayer (importAnswer=yes), host (slot 1,
fullSync), to-main-menu, stand-up, load-scene and smoke-solo; `ui/wait`, the `entities` `destroyed` list and the
screenshot cost line. Everything else compiles but is unverified in game:

* **Scene loading** builds a `GameManager.SceneLoadInfo` by hand; whether `BeginSceneTransition` needs more fields
  (e.g. a scene resource location) is unknown; `method=changeToScene` is the fallback. Loading without a valid gate
  may leave the hero misplaced.
* **Save loading** from the main menu via `UIManager.UIContinueGame(slot)` (or `GameManager.LoadGameFromUI`) is
  unverified, as is SSMP's host flow triggered that way.
* **Certificate pinning** overrides `CertificateHandler.ValidateCertificate` with `public` (the reference assembly
  is publicized; it is `protected` at runtime, which the runtime should accept).
* **Two instances on one PC** (Steam relaunch, single-instance enforcement) is unverified; see above.
* `isBossGuess` on entities is a heuristic; SSMP's own boss registry is not consulted.
* `time` uses `TimeManager.DebugTimeScale`, which SSMP's networking may not tolerate well at high values.
* Not yet run in game: `scene/map` (layer choice, one-way detection, hazard/interactable discovery, polygon
  simplification on real tilemap colliders), `hero/goto` (jump heuristics, stuck detection, gates, doors via Up),
  the goto-gate flow and nav-smoke (exercised against a simulated plugin only); the row-label fix (`harness
  selftest` checks the layout logic only); `ssmp/connect` `path=ui` and the join flow; `game/quit` + goodbye (a
  blocking HttpClient call inside `Application.quitting`; pinned self-signed certificates are not honoured there,
  so goodbye then fails and the session just expires).
* Not yet run in game (checked against a simulated plugin only): the `entity-coverage-sweep` (real scene list,
  gate fallback, timing), `world-sync-check` / `hero/act` (standing position, facing, attack reach), `perf`
  (frame sampler, SSMP `net_stats` consumption), `saves/hash` (real folder layout), `scenedata/list-candidates`,
  `entities details`, `three-player-up` / 3-player health scaling, `disconnect-handover`.
* Not yet run in game (built from the decompiled game, checked against a simulated plugin where possible):
  `cutscene/skip` (and the get-controllable flow using it), `hero/godmode` + `damage_prevented`,
  `hero/respawn-wait`, the climb `terrain` probe and `dashAttempt`, `scene/map full:true` (auto scale, standable
  floors, marks), `hero/set snapToFloor`, `playerdata/undo`, `fsm/list snapshot/compareTo`, the crash/log
  collector (paths of Unity crash folders and logs on the gaming PC, BepInEx's log file naming with two instances),
  `quit_requested`, and the repeat limiter under real log spam.


## Notes: god mode events, menu health, death-respawn safety

* `damage_prevented` is aggregated: one event per second per (`via`, `source`, `hazardType`) with `count`, summed `amount`, `windowMs`, last `hp`/`lastHit`. `via` is `HeroController.TakeDamage`, `PlayerData.TakeHealth`, `HeroController.TakeHealth` or `health-watch ...`.
* `status.game.mainMenuButtons` / `mainMenuBroken` (only at MAIN_MENU): number of active, interactable buttons on the main menu screen; 0 means a black/broken menu. `to-main-menu` checks it, runs `game/force-menu reload=true` (reloads Menu_Title) and, if the menu is still broken, fails with `menu_broken ... restart the game instance`.
* `boss-death-respawn`: default scene `Bone_04`; turns god mode off and refuses to run in a room with an active boss fight unless `allowBossArena=true`. A host stuck dead (hp 0, not PLAYING after `timeoutMs`, 30 s) is reported as `STUCK DEAD` and recovered via `to-main-menu`.

### Menu health and fight detection notes

* `status game.mainMenuBroken` is true at the main menu when it has no buttons, more than one active `EventSystem`
  (`game.eventSystems`) or more than one `UIManager` (`game.uiManagers`). `ssmp/open-menu` fails with `menu_broken` after
  10 s (`menuTimeoutMs`). `game/force-menu reload=true` reloads Menu_Title and then removes duplicate UIManagers/EventSystems
  (also after every forced return); `to-main-menu` runs this when the menu is broken and fails with "restart the game" otherwise.
* `to-main-menu` accepts either save folder afterwards (direct host/connect leaves `multiplayer` active).
* `same-scene` stands the heroes up first when `hero.atBench` (a bench refuses `/tp`).
* `entities`: `fightActiveCount` counts only boss-like entities (name contains "boss", BossSceneController, or `initHp >= bossMinHp`,
  default 120, or an explicit `name` filter) plus an active "Battle Scene"/"Boss Scene" FSM (`battleSceneActive`); other busy
  enemies are in `activeNonBossCount`. Entities carry `bossLike`.
* `playerdata/get` serializes collections/classes as JSON (`{type,count,items}` for collections, max 200 items).

### Scene list, summons, menu repair (notes)

* `scenes/list source=addressables` returns only REAL loadable scenes (Addressables keys `Scenes/NAME` resolving to a `SceneInstance`; the same address GameManager/SceneLoad use); every entry has `loadable`. `scene/load` fails fast with `scene_not_found` for names outside that set (no transition is started). The map list contains ~390 sub-pieces that are not scenes. `harness scenes-gen` (needs a running game) regenerates `scenes/all-scenes.txt` from that set (exclusions and unloadable variants kept) and writes `scenes/census-todo.txt` (loadable scenes the census lacks, plus stale census names).
* Summons: `entities details=true spawns=true` lists per entity the FSM actions with Spawn/Fling/Create/Instantiate/Summon in their type name (fsm, state, action, prefab, mechanism pool|create|prespawn|fling|spawner). The census stores them and aggregates `summoners` (type -> spawned prefabs/types) in `census.json`/`census.md`; `harness summoner-table [--format csv|md] [--out FILE]` exports them. Re-run the census to fill it. `entity-type-check` (check `spawn-parity`, `--var spawnParity=false` to skip) and `boss-defeat-shared` (`spawnParity` step) compare HealthManager objects that appear on host vs client by base name/count/timing and report host-only/client-only spawns with the spawner from the census.
* `game/force-menu` is conservative: it never destroys objects (extra EventSystems are only disabled, UIManagers untouched), reloads Menu_Title at most once, and answers `restartNeeded: true` (no direct scene loads) when the menu stays broken, `UIManager.GoToMainMenu` throws an NRE, there is no GameManager for 8 s, or the emergency return does not arrive.

## Event counts (daemon tally)

The daemon keeps the newest 200000 events in one ring buffer shared by all instances (`HARNESS_EVENT_CAPACITY` overrides it); a chatty instance (net_stats) evicts the rest within minutes. Next to the ring it keeps a bounded cumulative tally per source: counts by event name (max 400 distinct names) and by Error/Exception log text (max 200 distinct texts, numbers and ids normalised), the overflow under `(other)`. `GET /api/events/tally` returns it. A session stores the tally at its start and end; its report (`eventCounts` in the JSON, "Events and errors seen in this session" in the markdown) shows the difference, so errors and rare events are counted even when the lines are gone.

## Session 24 additions

- **Arena placement** (`boss-start`): `arenaX` (+ optional `arenaY`) puts BOTH heroes into the arena before any recipe/engage/BATTLE START; `arenaMinX`/`arenaMaxX` make the flow fail with an `ARENA:` assertion when a hero is outside. Data: `data/bosses.json` fields of the same names (Groal: 60 / 48 / 75.5). Bosses without them are not checked. `hero/set` with `x` and `snapToFloor` but no `y` searches the floor around the hero's current height.
- **Generic arena step** (`{"do":"arena"}`, `Flows/Arena.cs`, plugin `arena/probe`): in `boss-start` (before the recipe's remote event, and after the fight started) and in `boss-defeat-shared` (kill loop start) BOTH heroes are checked against the arena and the boss: inside the arena (data `arenaMinX`/`arenaMaxX`, else the camera lock area containing the boss, else one camera view around the boss), boss in the hero's camera view, same lock zone. A hero that is out is moved onto a probed floor spot (no hazard, no terrain, not in the boss), the heroes on different sides, at least 3 units apart. A flying/hidden boss (outside the arena, or `arenaRef: "arena"` in the data) is not chased: the arena centre is the reference. Heroes in an intro (not controllable) are waited for, never moved. The step never fails: its result lists where both heroes and the boss are, in view or not, moved or not; a hero that cannot be placed (no floor, client a scene behind, not controllable) is a `WARNING` in the summary. `arenaCheck=false` skips it. `arenaHint` in bosses.json = observed hero spots, documentation only.
- **Originals journal** (`originals` scenario step, `Flows/Originals.cs`): `boss-start` records the original value of the defeated/encountered flags, `blackThreadWorld`, required flags, the respawn point (`respawnScene`, `respawnMarkerName`, `respawnType`, `mapZone`) and the arena item in `<report dir>/boss-originals/<instance>.json` before its first change (first writer wins: a start after an aborted run keeps the true original and lists the values the aborted run left changed). `boss-restore` sets them back, reads them back and FAILS the flow when a value is not back (journal kept; wrong save slot = nothing written).
- **Engage recipes**: the engage step never overwrites a hand-written recipe or one with `"verified": true` (override or shipped) and keeps a replaced auto recipe as `NAME.json.prev-TIMESTAMP`.
- **boss-matrix**: a boss with `preferSceneHost` that matches no pair host is not planned (warning) instead of failing on the 100% save; `--ignore-prefer-scene-host` plans it anyway.
- **Entity matrix**: check `corpses` counts the new `Corpse *` objects near each killed entity on host and client; a result only where the host leaves a corpse (then both must have exactly one), otherwise informational.

## Flag map (which room uses which PlayerData field)

`harness flag-map --instance pc-a [--slot 3]` with a game loaded in SSMP's multiplayer save folder. Use games that host
alone or are not connected: rooms entered on a tour set flags, which would reach other players. Save writes are blocked
(`save/block`) for the whole tour; at the end PlayerData and SceneData are compared, put back, the game returns to the
menu without saving and the save folders are hashed again. One file per room under `OUT/scenes`, so a rerun resumes.
`--analyse --out DIR` rebuilds the reports without a game. A field that only C# code names is not found. Each scene
file also lists the saved objects (`result.items`, geo rocks included) with `name`, `savedId`, `savedScene` (what the
game saves them under) and `semi`; files of older runs lack these fields, so record into a new `--out` to get them.

## Sound check

```
harness sound-check --host A --client B --seconds 60 --mark "Widow, fight"   [--rtt MS] [--out DIR]
harness sound-check --replay DIR
harness fight-batch --host A --client B --bosses ... --sound      # the same around fight, killhost and killclient
```

The plugin (`sound/record`, `sound/read`; off until asked, nothing hooked before) logs what a game plays: every audio source that starts and stops (polled each frame), every `PlayOneShot`, the random clip table a clip was picked from, volume, pitch, loop, owner, position and fading distance, where its own ears and hero are, the music and atmos cue and the mixer snapshots. The command compares the two on one clock and prints one line: `ok` (exit 0), `differs: ...` (1) or `cannot judge: ...` (2). `DIR` holds `verdict.md`, `verdict.json`, `host.jsonl.gz`, `client.jsonl.gz`. In a fight batch the line is added to the step's note and does not decide the step.

Compared only while both games are playing in the same room. Variants of one sound (one random table, or names that differ by a number or letter suffix) are one family, and different lines that one object (not a pooled `Audio Player`) played at the same instant count as each game's own random pick (a note). A pooled player's sound on one game only, within 0.5 s after an `entities/damage` there, is the test's own (a note; needs the plugin that logs the hit); two sounds are the same within 0.3 s plus the round trip (`--rtt`, 200 ms). A sound counts as missing only where the other game's ears would have heard it. Reported: a sound one game never played (once is enough), or lacks twice or more in one direction only; a loop missing, extra or still playing at the end (2 s or more); another music or atmos cue or music/atmos snapshot (3 s); volume twice as high or low (at least two matches). Single mismatches of a sound both play are notes.

Cannot judge: how loud a mixer makes a group (only which snapshot it was told to use) or how anything sounds; the players' own sounds (hero and the other player's figure), UI sounds, and one-sided sounds within 2 units of the own hero; custom fade curves are taken as linear for the other game's ears; occlusion and effects; a `Play()` the engine calls without going through the script method is still seen by polling, a `PlayOneShot` of that kind is not; sounds shorter than a frame. Random ambient sounds and clips with a chance to play can show as notes, rarely as differences: look at the count.
