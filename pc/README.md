# PC launcher agent (`ssmp-launcher.sh`)

Runs in **Git Bash on the Windows gaming PC**. It long-polls the harness daemon over HTTPS (outbound only, through nginx
`/agent/launcher/`) and does what the server asks, but only from a fixed list: start / stop / kill game instances, install a
test kit, report status, capture the launch command, update itself. Nothing else can be requested.

## One-time setup on the PC

1. Make a folder, e.g. `C:\ssmp-launcher`, and copy into it from the repo: `pc/ssmp-launcher.sh`, and
   `dist/gaia-ca.crt` (the internal CA; Git's curl does not use the Windows certificate store).
2. Open Git Bash there and run `bash ssmp-launcher.sh`. It creates `launcher.conf` from a template and exits.
3. Edit `launcher.conf`:
   * `LAUNCHER_TOKEN` = output of `harness launcher-token` on the server (this is **not** the game plugin token).
   * `CA_CERT="$HERE/gaia-ca.crt"`
   * `PC_ID` any name for this PC (`gaming-pc`), `SERVER_URL="https://ssmp-harness.atlas.internal"`.
   * `GAME_DIR` = the game install, Git Bash style (`/u/SteamLibrary/steamapps/common/Hollow Knight Silksong`) and
     `GAME_EXE` (`Hollow Knight Silksong.exe`). Forward slashes only.
   * `PROFILES=( "p1|<profile dir>" )`: the mod profile(s), the folder that holds `BepInEx/` (for Gale:
     `$HOME/AppData/Roaming/com.kesomannen.gale/hollow-knight-silksong/profiles/SSMP-Custom`). A second profile `p2` for two
     mod versions side by side: add `"p2|.../profiles/SSMP-Custom-2"` and give the instances a profile:
     `INSTANCES=("pc-a|p1" "pc-a-2|p1" "pc-a-3|p2" "pc-a-4|p2")`. All profiles share the one game install and save directory.
     Without `PROFILES` the kit goes into `<game dir>/BepInEx/plugins`.
   * `INSTANCES`: `pc-a`, `pc-a-2`, `pc-a-3`, `pc-a-4` (the names the plugins use; the launcher passes
     `--harness-instance=<name>`). Entry format `name|profile|game dir|exe|extra args` for per-instance overrides.
   For tests with up to eight games add `pc-a-5` ... `pc-a-8` with a profile each, e.g. `"pc-a-5|p1"` `"pc-a-6|p1"`
   `"pc-a-7|p2"` `"pc-a-8|p2"` (four games per profile). Nothing else is needed: the launcher and daemon take any instance name
   (letters, digits, `. _ -`, max 32) and have no limit on instances or copies per profile; `deploy` to a profile needs all of
   its instances stopped. BepInEx gives only the first five copies of one profile a log file, so keep it at four each.
4. **Capture how the game is started.** Start ONE game the way you normally do (Gale's launch button), then in Git Bash:
   `bash ssmp-launcher.sh capture` (or `harness pc capture-launch` on the server). The command line is stored in
   `launch-template.conf`. `start <instance>` then replays exactly that command with `--harness-instance=<name>` appended; when
   the template names a profile (Doorstop `--doorstop-target-assembly ...\<profile>\BepInEx\core\BepInEx.Preloader.dll`) it is
   re-targeted to the instance's profile. Close that game afterwards. Without a template the launcher builds the Doorstop
   command itself from the profile (needs `winhttp.dll`/doorstop config next to the exe, which Gale normally copies there).
   Working directory is the exe's folder. Re-run `capture` if Gale's launch command changes.
5. Run it: `bash ssmp-launcher.sh`. Ctrl+C exits cleanly and leaves running games alone. Check: `bash ssmp-launcher.sh --status`
   prints local state as JSON without contacting the server; on the server `harness pc status`.

Log: `state/launcher.log`. State (pids, downloads, plugin backups) lives in `state/` next to the script.

## Autostart at logon (not installed automatically)

Run once in cmd (adjust paths; the game needs the interactive desktop, so use the logon trigger of your own user):

    schtasks /Create /TN "SSMP launcher" /SC ONLOGON /RL LIMITED /TR "\"C:\Program Files\Git\bin\bash.exe\" -l -c \"/c/ssmp-launcher/ssmp-launcher.sh\""

Remove with `schtasks /Delete /TN "SSMP launcher" /F`.

## What the server can do (from the server: `harness pc ...`)

| Command | Effect on the PC |
| --- | --- |
| `pc start <inst\|all>` | launch (skips an instance that is already running), `STAGGER_SECONDS` apart |
| `pc stop <inst\|all>` | plugin gets `game/quit` first; the launcher waits `--grace` s (45), kills only what is still alive |
| `pc kill <inst\|all>` | `taskkill` of that instance's own processes |
| `pc restart <inst\|all>` | stop, start, wait until connected |
| `pc deploy [kit] [--profile p] [--restart]` | install the kit; with `--restart` the profile's instances are stopped, then started and verified |
| `pc status`, `pc capture-launch`, `pc self-update`, `pc wait-connected`, `pc kits` | |

## Security model

* **Outbound only**, separate **launcher token** (`X-Launcher-Token`, from `harness launcher-token`); the plugin token does not
  work on `/agent/launcher/` and the launcher token does not work on the plugin endpoints. Kept in `launcher.conf` and a curl
  config file under `state/` (never on a command line, never logged).
* **Allowlisted actions only**: `start stop kill deploy status capture-launch self-update`. The server sends no paths and no
  commands: instance names must exist in `launcher.conf`, profile names too, kit names must match
  `ssmp-test-kit-<hex>-<hex>.zip` / `latest`, hashes are 64 hex digits. Anything else is rejected and reported. The game command
  line comes only from `launcher.conf` / the locally captured `launch-template.conf`.
* **Kills only own processes**: a process is touched only if its image is the configured exe and its command line carries exactly
  `--harness-instance=<that instance>` (the pid file is a second, verified source). A game started by hand without that argument is
  never killed, and makes `deploy` refuse.
* **Deploy**: refused while any instance of the target profile runs (or any unaccounted game process). The kit is downloaded
  from the daemon, checked against the sha256 (and size) the daemon announced, **every zip entry is validated before extraction**
  (only `BepInEx/plugins/SSMP/**` and `BepInEx/plugins/SSMPTestHarness/**`; no `..`, absolute paths, backslashes, drive letters,
  symlinks), extracted to a staging folder, re-checked on disk, then the two folders replace the profile's. The previous two folders
  are kept in `state/backups/<id>/<timestamp>` (last 3), and restored if the copy fails. Nothing else in the profile is touched
  (`BepInEx/config`, other plugins stay).
* **Self-update** is off unless `ALLOW_SELF_UPDATE=1` is set in launcher.conf. It replaces only the launcher script itself, sha256 verified, `bash -n` checked, previous copy kept as `.bak`.
* Daemon side: the kit directory is the only directory served (strict name pattern, no path separators); `/api` stays
  local-only (loopback, no proxy headers); nginx exposes only `/agent/`.
* Not protected: anyone holding the launcher token can start/stop/kill the configured instances and install any kit that is in
  the server's dist folder. Rotate with `harness launcher-token --regenerate` (effective within seconds, no restart).
