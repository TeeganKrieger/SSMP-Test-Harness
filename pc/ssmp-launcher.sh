#!/usr/bin/env bash
# ssmp-launcher.sh - PC launcher agent for the SSMP test harness (runs in Git Bash on the Windows gaming PC).
#
# Long-polls the harness daemon (HTTPS, outbound only, through nginx /agent/launcher/) and executes ONLY this fixed set of actions:
#   start <instance|all>   launch the game for a configured instance (--harness-instance=<name>)
#   stop  <instance|all>   wait for the game to quit (the daemon asked the plugin to quit first), kill only as a fallback
#   kill  <instance|all>   taskkill the instance's own process(es)
#   deploy <kit>           install an SSMP test kit (BepInEx/plugins/SSMP and SSMPTestHarness only; refused while a game runs)
#   status                 running instances, installed plugin versions, script version
#   capture-launch         read the command line of a game that is running right now (e.g. started by the Gale mod manager) and
#                          save it as the launch template that `start` replays (also: bash ssmp-launcher.sh capture)
#   self-update            replace this script by the daemon's copy (sha256 verified)
# The server never sends paths or commands: instance names must exist in launcher.conf, kit names must match
# ssmp-test-kit-<hex>-<hex>.zip, everything is regex-validated here again. See pc/README.md.
#
# Usage: bash ssmp-launcher.sh [capture] [--once] [--status] [--help] [--version]
SCRIPT_VERSION="0.1.0"

SCRIPT_PATH="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
HERE="$(dirname "$SCRIPT_PATH")"
CONF="${SSMP_LAUNCHER_CONF:-$HERE/launcher.conf}"
STATE="${SSMP_LAUNCHER_STATE:-$HERE/state}"
LOG="$STATE/launcher.log"
ORIG_ARGS=("$@")

# Git Bash must not rewrite /PID, /T, env values etc. into Windows paths.
export MSYS2_ARG_CONV_EXCL='*'
export MSYS2_ENV_CONV_EXCL='L_*'

# ------------------------------------------------------------------------------------------------------------------------
# logging / json helpers
# ------------------------------------------------------------------------------------------------------------------------
log() {
    local line
    line="$(date '+%Y-%m-%d %H:%M:%S') $*"
    printf '%s\n' "$line" >&2
    [ -d "$STATE" ] && printf '%s\n' "$line" >>"$LOG" 2>/dev/null
    return 0
}

die() { log "FATAL: $*"; exit 2; }

jesc() {
    local s=$1
    s=${s//\\/\\\\}
    s=${s//\"/\\\"}
    s=${s//$'\r'/}
    s=${s//$'\n'/\\n}
    s=${s//$'\t'/\\t}
    printf '%s' "$s"
}

# ------------------------------------------------------------------------------------------------------------------------
# platform layer: Windows (Git Bash) or "fake" (SSMP_LAUNCHER_FAKE=1, Linux, for tests only)
# ------------------------------------------------------------------------------------------------------------------------
PLATFORM=""
detect_platform() {
    case "$(uname -s)" in
        MINGW* | MSYS* | CYGWIN*) PLATFORM=windows ;;
        *)
            if [ "${SSMP_LAUNCHER_FAKE:-}" = 1 ]; then PLATFORM=fake; else die "this script is for Git Bash on Windows (set SSMP_LAUNCHER_FAKE=1 only for tests)"; fi
            ;;
    esac
}

to_unix() { if [ "$PLATFORM" = windows ]; then cygpath -u -- "$1"; else printf '%s' "$1"; fi; }
to_win() { if [ "$PLATFORM" = windows ]; then cygpath -w -- "$1"; else printf '%s' "$1"; fi; }
to_mixed() { if [ "$PLATFORM" = windows ]; then cygpath -m -- "$1"; else printf '%s' "$1"; fi; }

# PowerShell helper scripts (fixed text, written by this script; all inputs arrive through L_* environment variables, never
# spliced into a command line).
write_ps_helpers() {
    mkdir -p "$STATE/ps"
    cat >"$STATE/ps/find.ps1" <<'PSEOF'
# Prints "pid<TAB>uptimeSeconds" for processes named $env:L_EXE; with $env:L_INST only those whose command line carries
# --harness-instance=<L_INST> (exact name).
$n = $env:L_EXE
$i = $env:L_INST
$rx = $null
if ($i) { $rx = '--harness-instance=' + [regex]::Escape($i) + '(?=$|[\s"])' }
Get-CimInstance Win32_Process -Filter ("Name='" + $n.Replace("'", "''") + "'") | Where-Object {
    (-not $rx) -or ($_.CommandLine -and ($_.CommandLine -match $rx))
} | ForEach-Object { "{0}`t{1}" -f $_.ProcessId, [int]((Get-Date) - $_.CreationDate).TotalSeconds }
PSEOF
    cat >"$STATE/ps/info.ps1" <<'PSEOF'
# Prints "name<TAB>uptimeSeconds<TAB>commandline" of process $env:L_PID (nothing if it does not exist).
$p = Get-CimInstance Win32_Process -Filter ("ProcessId=" + [int]$env:L_PID)
if ($p) { "{0}`t{1}`t{2}" -f $p.Name, [int]((Get-Date) - $p.CreationDate).TotalSeconds, $p.CommandLine }
PSEOF
    cat >"$STATE/ps/start.ps1" <<'PSEOF'
# Starts $env:L_EXE with $env:L_ARGS in $env:L_DIR and prints the new process id.
if ($env:L_APPID) { $env:SteamAppId = $env:L_APPID; $env:SteamGameId = $env:L_APPID }
$p = Start-Process -FilePath $env:L_EXE -ArgumentList $env:L_ARGS -WorkingDirectory $env:L_DIR -PassThru
Write-Output $p.Id
PSEOF
    cat >"$STATE/ps/capture.ps1" <<'PSEOF'
# Prints EXE=/ARGS=/PID= of the first running process named $env:L_EXE; ARGS is its command line without the exe and without
# any --harness-instance argument.
$n = $env:L_EXE
$p = Get-CimInstance Win32_Process -Filter ("Name='" + $n.Replace("'", "''") + "'") | Where-Object { $_.CommandLine } | Select-Object -First 1
if ($p) {
    $cl = $p.CommandLine
    if ($cl.StartsWith('"')) { $end = $cl.IndexOf('"', 1); $rest = $cl.Substring($end + 1) }
    else { $sp = $cl.IndexOf(' '); if ($sp -ge 0) { $rest = $cl.Substring($sp) } else { $rest = '' } }
    $rest = ($rest -replace '\s*--harness-instance(=|\s+)("[^"]*"|\S+)', '').Trim()
    "EXE=" + $p.ExecutablePath
    "ARGS=" + $rest
    "PID=" + $p.ProcessId
}
PSEOF
    cat >"$STATE/ps/zip.ps1" <<'PSEOF'
param([string]$Mode)
Add-Type -AssemblyName System.IO.Compression.FileSystem
if ($Mode -eq 'list') {
    $z = [IO.Compression.ZipFile]::OpenRead($env:L_ZIP)
    try { $z.Entries | ForEach-Object { $_.FullName } } finally { $z.Dispose() }
} elseif ($Mode -eq 'extract') {
    [IO.Compression.ZipFile]::ExtractToDirectory($env:L_ZIP, $env:L_DEST)
}
PSEOF
}

# ps_run <helper> [args...] ; inputs in L_* env. Output with CR stripped.
ps_run() {
    local script
    script="$(cygpath -w "$STATE/ps/$1")"
    shift
    powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$script" "$@" </dev/null 2>/dev/null | tr -d '\r'
}

# proc_find <exe basename> [instance]  -> lines "pid<TAB>uptime"
proc_find() {
    local exe=$1 inst=${2:-}
    if [ "$PLATFORM" = windows ]; then
        L_EXE="$exe" L_INST="$inst" ps_run find.ps1
    else
        local pid et args
        ps -eo pid=,etimes=,args= | while read -r pid et args; do
            [ "$pid" = "$$" ] && continue
            [[ "$args" == *"$exe"* ]] || continue
            if [ -n "$inst" ]; then [[ "$args " == *"--harness-instance=$inst "* ]] || continue; fi
            printf '%s\t%s\n' "$pid" "$et"
        done
    fi
}

# proc_info <pid> -> "name<TAB>uptime<TAB>cmdline" (empty when gone)
proc_info() {
    if [ "$PLATFORM" = windows ]; then
        L_PID="$1" ps_run info.ps1
    else
        local et args
        read -r et args < <(ps -p "$1" -o etimes=,args= 2>/dev/null) || return 0
        [ -n "$args" ] && printf '%s\t%s\t%s\n' "${args%% *}" "$et" "$args"
    fi
}

# proc_start <exe unix path> <workdir unix path> <args string> -> pid on stdout
proc_start() {
    local exe=$1 dir=$2 args=$3
    if [ "$PLATFORM" = windows ]; then
        L_EXE="$(to_win "$exe")" L_DIR="$(to_win "$dir")" L_ARGS="$args" ps_run start.ps1
    else
        # shellcheck disable=SC2086
        (cd "$dir" || exit 1; setsid "$exe" $args >/dev/null 2>&1 </dev/null & echo $!)
    fi
}

# proc_capture <exe basename> -> EXE=/ARGS=/PID= lines of a running game (ARGS without any --harness-instance)
proc_capture() {
    if [ "$PLATFORM" = windows ]; then
        L_EXE="$1" ps_run capture.ps1
    else
        local pid args
        ps -eo pid=,args= | while read -r pid args; do
            [[ "$args " == *"/$1 "* ]] || continue
            args="$(sed -E 's/ *--harness-instance[= ][^ ]*//g' <<<"$args")"
            args="${args#* }"
            printf 'EXE=%s\nARGS=%s\nPID=%s\n' "${args%% *}" "${args#* }" "$pid"
            break
        done
    fi
}

proc_kill() {
    if [ "$PLATFORM" = windows ]; then
        taskkill /PID "$1" /T /F >/dev/null 2>&1
    else
        kill -9 "$1" 2>/dev/null
    fi
}

# ------------------------------------------------------------------------------------------------------------------------
# configuration
# ------------------------------------------------------------------------------------------------------------------------
write_conf_template() {
    cat >"$CONF" <<'CONFEOF'
# launcher.conf for ssmp-launcher.sh (sourced by bash; keep the quotes). $HERE is the folder of the script.
# Paths: use forward slashes (C:/Games/...) or single quotes.

# Harness daemon as the PC reaches it (nginx exposes /agent/ only) and a name for this PC (letters, digits . _ -).
SERVER_URL="https://ssmp-harness.atlas.internal"
PC_ID="gaming-pc"

# The LAUNCHER token: `harness launcher-token` on the server. NOT the plugin token.
LAUNCHER_TOKEN=""

# PEM file of the internal CA (curl in Git Bash does not use the Windows certificate store). Copy dist/gaia-ca.crt next
# to this script and set: CA_CERT="$HERE/gaia-ca.crt". Empty = curl's default bundle.
CA_CERT=""

# Default game folder / executable (instances without their own below use these).
GAME_DIR="/u/SteamLibrary/steamapps/common/Hollow Knight Silksong"
GAME_EXE="Hollow Knight Silksong.exe"

# Mod profiles (e.g. Gale profiles), each holding its own BepInEx/ ; entries are   name|profile dir.   `deploy` installs a kit into
# <profile dir>/BepInEx/plugins/ (one profile or all), and `start` points the game at the instance's profile. Several profiles
# let two mod versions run side by side (all profiles share the one game install and its save directory).
# Empty list = BepInEx lives in the game dir (kit goes there) and there is a single implicit profile "default".
PROFILES=(
  "p1|$HOME/AppData/Roaming/com.kesomannen.gale/hollow-knight-silksong/profiles/SSMP-Custom"
  # "p2|$HOME/AppData/Roaming/com.kesomannen.gale/hollow-knight-silksong/profiles/SSMP-Custom-2"
)

# How `start` launches the game: it replays the command line captured from a game that was started once the way you normally
# start it (Gale, Steam, ...): launch one instance by hand, then run `bash ssmp-launcher.sh capture` (saved in
# launch-template.conf next to this file). Without a template the launcher builds a Doorstop command from the instance's profile.

# Written as steam_appid.txt next to the exe when it differs ("" = never write it). Silksong: 1030300.
STEAM_APPID="1030300"
# Allow the server to replace this script (harness pc self-update). Off by default: turn on only if you
# want script updates without copying the file yourself.
ALLOW_SELF_UPDATE=0

# Seconds between two game launches of one start command, and how long `stop` waits for a game to quit by itself before
# it is killed.
STAGGER_SECONDS=20
STOP_GRACE_SECONDS=45

# Instances. Every entry is   name   or   name|profile|game dir|exe|extra arguments   (empty fields = defaults: first profile,
# GAME_DIR, GAME_EXE). The launcher always passes --harness-instance=<name>. One shared game folder (all entries just names)
# or one folder per instance both work. Two profiles, e.g. long tests on p1 and fresh fixes on p2:
#   "pc-a|p1"  "pc-a-2|p1"  "pc-a-3|p2"  "pc-a-4|p2"
INSTANCES=(
  "pc-a"
  "pc-a-2"
  "pc-a-3"
  "pc-a-4"
)
CONFEOF
}

declare -A INST_DIR INST_EXE INST_EXTRA
INST_NAMES=()
ALLOW_SELF_UPDATE=0 GAME_DIR="" GAME_EXE="" STEAM_APPID="" STAGGER_SECONDS=20 STOP_GRACE_SECONDS=45
SERVER_URL="" PC_ID="" LAUNCHER_TOKEN="" CA_CERT=""
PROFILES=()
declare -A PROF_DIR INST_PROFILE
PROF_NAMES=()
TEMPLATE_FILE="$HERE/launch-template.conf"
INSTANCES=()

load_config() {
    if [ ! -f "$CONF" ]; then
        write_conf_template
        echo "Created $CONF from the template. Edit it (LAUNCHER_TOKEN, CA_CERT, GAME_DIR, INSTANCES) and run this script again." >&2
        exit 2
    fi
    # shellcheck disable=SC1090
    . "$CONF"
    [[ "$SERVER_URL" =~ ^https?://[A-Za-z0-9.:-]+$ ]] || die "SERVER_URL must look like https://host[:port] (no path)"
    SERVER_URL="${SERVER_URL%/}"
    [[ "$PC_ID" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$ ]] || die "PC_ID must be letters, digits, . _ - (max 32)"
    [ -n "$LAUNCHER_TOKEN" ] || die "LAUNCHER_TOKEN is empty in $CONF (run 'harness launcher-token' on the server)"
    [[ "$LAUNCHER_TOKEN" =~ ^[A-Za-z0-9._-]+$ ]] || die "LAUNCHER_TOKEN has unexpected characters"
    [[ "$STAGGER_SECONDS" =~ ^[0-9]{1,3}$ ]] || die "STAGGER_SECONDS must be a number"
    [[ "$STOP_GRACE_SECONDS" =~ ^[0-9]{1,3}$ ]] || die "STOP_GRACE_SECONDS must be a number"
    if [ -n "$STEAM_APPID" ] && ! [[ "$STEAM_APPID" =~ ^[0-9]{1,10}$ ]]; then die "STEAM_APPID must be digits"; fi
    local pe pn pd
    for pe in "${PROFILES[@]+"${PROFILES[@]}"}"; do
        IFS='|' read -r pn pd <<<"$pe"
        [[ "$pn" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$ ]] && [ "$pn" != all ] || die "bad profile name '$pn' in PROFILES"
        [ -z "${PROF_DIR[$pn]+x}" ] || die "profile '$pn' listed twice"
        [ -d "$(to_unix "$pd")/BepInEx" ] || die "profile '$pn': no BepInEx folder in $pd"
        PROF_DIR[$pn]="$pd"
        PROF_NAMES+=("$pn")
    done
    if [ -n "$CA_CERT" ]; then [ -f "$CA_CERT" ] || die "CA_CERT file not found: $CA_CERT"; fi
    [ "${#INSTANCES[@]}" -gt 0 ] || die "INSTANCES is empty in $CONF"
    local entry name dir exe extra
    for entry in "${INSTANCES[@]}"; do
        local prof
        IFS='|' read -r name prof dir exe extra <<<"$entry"
        if [ "${#PROF_NAMES[@]}" -gt 0 ]; then
            prof="${prof:-${PROF_NAMES[0]}}"
            [ -n "${PROF_DIR[$prof]+x}" ] || die "instance '$name': unknown profile '$prof' (PROFILES: ${PROF_NAMES[*]})"
        else
            prof=default
        fi
        INST_PROFILE[$name]="$prof"
        [[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$ ]] || die "bad instance name '$name' in INSTANCES"
        [ -z "${INST_DIR[$name]+x}" ] || die "instance '$name' listed twice"
        dir="${dir:-$GAME_DIR}"
        exe="${exe:-$GAME_EXE}"
        [ -n "$dir" ] || die "instance '$name': no game dir (GAME_DIR or per-instance)"
        [[ "$exe" =~ ^[A-Za-z0-9._\ -]+\.exe$ ]] || die "instance '$name': exe must be a plain file name ending in .exe (got '$exe')"
        if [[ "$extra" == *'--harness-instance'* ]]; then die "instance '$name': do not put --harness-instance in the extra arguments; the launcher adds it"; fi
        INST_NAMES+=("$name")
        INST_DIR[$name]="$dir"
        INST_EXE[$name]="$exe"
        INST_EXTRA[$name]="$extra"
    done
}

# Folder that holds BepInEx/ for an instance (unix path).
inst_root() { if [ "${#PROF_NAMES[@]}" -gt 0 ]; then to_unix "${PROF_DIR[${INST_PROFILE[$1]}]}"; else to_unix "${INST_DIR[$1]}"; fi; }

# Profile directory (unix) for an instance, or empty without profiles.
inst_profile_dir() { [ "${#PROF_NAMES[@]}" -gt 0 ] && to_unix "${PROF_DIR[${INST_PROFILE[$1]}]}"; }

# Profile path as written in a Doorstop command line (the folder before BepInEx\core\BepInEx.Preloader.dll).
profile_in_args() {
    local re='(^|[ "=])(([A-Za-z]:)?[\\/][^"]*)[\\/]BepInEx[\\/]core[\\/]BepInEx\.Preloader\.dll'
    if [[ "$1" =~ $re ]]; then printf '%s' "${BASH_REMATCH[2]}"; fi
}

tmpl_get() { sed -n "s/^$1=//p" "$TEMPLATE_FILE" 2>/dev/null | head -n1 | tr -d '\r'; }

# build_launch <name> -> LAUNCH_EXE (unix), LAUNCH_CWD (unix), LAUNCH_ARGS; returns 1 with LAUNCH_ERR set
build_launch() {
    local name=$1 extra="${INST_EXTRA[$1]}" exe="${INST_EXE[$1]}" targs texe
    LAUNCH_ERR=""
    if [ -f "$TEMPLATE_FILE" ] && [ -n "$(tmpl_get EXE)" ]; then
        texe="$(to_unix "$(tmpl_get EXE)")"
        targs="$(tmpl_get ARGS)"
        if [ ! -f "$texe" ]; then LAUNCH_ERR="template exe not found: $texe (re-run capture)"; return 1; fi
        if [ "$(basename "$texe" | tr 'A-Z' 'a-z')" != "$(tr 'A-Z' 'a-z' <<<"$exe")" ]; then LAUNCH_ERR="template exe $(basename "$texe") is not the configured exe '$exe'"; return 1; fi
        LAUNCH_EXE="$texe"
        LAUNCH_CWD="$(dirname "$texe")"
        # Re-target the captured profile path to this instance's profile (same slash style as in the captured command).
        local tprof pdir newp
        tprof="$(tmpl_get PROFILE)"
        [ -z "$tprof" ] && tprof="$(profile_in_args "$targs")"
        pdir="$(inst_profile_dir "$name")"
        if [ -n "$tprof" ] && [ -n "$pdir" ]; then
            if [[ "$tprof" == *\\* ]]; then newp="$(to_win "$pdir")"; else newp="$(to_mixed "$pdir")"; fi
            targs="${targs//"$tprof"/$newp}"
        fi
        LAUNCH_ARGS="${targs:+$targs }--harness-instance=$name${extra:+ $extra}"
        return 0
    fi
    # No template: plain game start, or a Doorstop command pointing at the profile.
    local dir
    dir="$(to_unix "${INST_DIR[$name]}")"
    LAUNCH_EXE="$dir/$exe"
    LAUNCH_CWD="$dir"
    [ -f "$LAUNCH_EXE" ] || { LAUNCH_ERR="exe not found: ${INST_DIR[$name]}/$exe"; return 1; }
    LAUNCH_ARGS=""
    local profdir
    profdir="$(inst_profile_dir "$name")"
    if [ -n "$profdir" ]; then
        local ver major pre
        ver="$(head -n1 "$profdir/.doorstop_version" 2>/dev/null | tr -d '\r ')"
        major="${ver%%.*}"
        pre="$(to_win "$profdir/BepInEx/core/BepInEx.Preloader.dll")"
        if [ "$major" = 3 ]; then LAUNCH_ARGS="--doorstop-enable true --doorstop-target \"$pre\" "; else LAUNCH_ARGS="--doorstop-enabled true --doorstop-target-assembly \"$pre\" "; fi
        [ -f "$dir/winhttp.dll" ] || log "WARNING: $dir/winhttp.dll missing: Doorstop will not load; use a captured launch template (capture)"
    fi
    LAUNCH_ARGS+="--harness-instance=$name${extra:+ $extra}"
    return 0
}

is_instance() { [ -n "${INST_DIR[$1]+x}" ]; }

# ------------------------------------------------------------------------------------------------------------------------
# HTTP
# ------------------------------------------------------------------------------------------------------------------------
BASE="" CURL_CFG="" MACHINE=""

init_http() {
    BASE="$SERVER_URL/agent/launcher"
    CURL_CFG="$STATE/curl.cfg"
    : >"$CURL_CFG"
    chmod 600 "$CURL_CFG" 2>/dev/null
    {
        printf 'header = "X-Launcher-Token: %s"\n' "$LAUNCHER_TOKEN"
        if [ -n "$CA_CERT" ]; then printf 'cacert = "%s"\n' "$(to_mixed "$CA_CERT")"; fi
        printf 'connect-timeout = 15\n'
        # Windows curl may use Schannel, which fails on an internal CA without a reachable revocation list
        # (CRYPT_E_NO_REVOCATION_CHECK); other TLS backends ignore this option.
        if [ "$PLATFORM" = windows ]; then printf 'ssl-no-revoke\n'; fi
    } >>"$CURL_CFG"
    MACHINE="${COMPUTERNAME:-$(hostname)}"
    MACHINE="${MACHINE//[^A-Za-z0-9._-]/_}"
}

# http <outfile> curl-args... ; prints the HTTP status code (000 on transport failure)
http() {
    local out=$1
    shift
    local code
    # Windows paths for curl.exe: do not rely on the MSYS path conversion (off when MSYS_NO_PATHCONV is set)
    code="$(curl -sS -K "$(to_mixed "$CURL_CFG")" -o "$(to_mixed "$out")" -w '%{http_code}' "$@" 2>>"$LOG")" || code="000"
    printf '%s' "$code"
}

post_json() { # <endpoint-with-query> <file>
    http "$STATE/tmp/post.out" -X POST -H 'Content-Type: application/json' --data-binary "@$(to_mixed "$2")" --max-time 60 "$BASE/$1"
}

# ------------------------------------------------------------------------------------------------------------------------
# instance helpers
# ------------------------------------------------------------------------------------------------------------------------
# inst_pids <name> -> "pid<TAB>uptime" lines of this instance's processes: command line carries its --harness-instance=<name>
# (plus the recorded pid file, but only if that process is the right exe with that very argument).
inst_pids() {
    local name=$1 exe="${INST_EXE[$1]}" line pid
    {
        proc_find "$exe" "$name"
        if [ -f "$STATE/pids/$name.pid" ]; then
            pid="$(cat "$STATE/pids/$name.pid")"
            if [[ "$pid" =~ ^[0-9]+$ ]]; then
                line="$(proc_info "$pid")"
                local pname up cmd
                IFS=$'\t' read -r pname up cmd <<<"$line"
                if [ -n "$line" ] && [ "${pname,,}" = "${exe,,}" -o "$PLATFORM" = fake ] && [[ "$cmd " == *"--harness-instance=$name "* || "$cmd" == *"--harness-instance=$name\""* ]]; then
                    printf '%s\t%s\n' "$pid" "$up"
                fi
            fi
        fi
    } | sort -u -k1,1n | awk -F'\t' '!seen[$1]++'
}

targets() { # <instance|all>
    if [ "$1" = all ]; then printf '%s\n' "${INST_NAMES[@]}"; else printf '%s\n' "$1"; fi
}

RES_ITEMS=""
res_add() { # name result [pid] [detail]
    local item
    item="{\"name\":\"$(jesc "$1")\",\"result\":\"$(jesc "$2")\""
    [ -n "${3:-}" ] && item+=",\"pid\":$3"
    [ -n "${4:-}" ] && item+=",\"detail\":\"$(jesc "$4")\""
    item+="}"
    RES_ITEMS+="${RES_ITEMS:+,}$item"
}

# ------------------------------------------------------------------------------------------------------------------------
# actions (each sets ACT_OK=1|0, ACT_MSG, ACT_DATA json)
# ------------------------------------------------------------------------------------------------------------------------
ACT_OK=0 ACT_MSG="" ACT_DATA="null"

act_start() { # target stagger
    local target=$1 stagger=$2 name n=0 failed=0 started=0
    [ "$stagger" = "-" ] && stagger=$STAGGER_SECONDS
    RES_ITEMS=""
    while read -r name; do
        local pids
        pids="$(inst_pids "$name" | cut -f1 | tr '\n' ' ')"
        if [ -n "${pids// /}" ]; then
            res_add "$name" "already running" "${pids%% *}"
            continue
        fi
        if ! build_launch "$name"; then
            res_add "$name" "failed" "" "$LAUNCH_ERR"
            failed=1
            continue
        fi
        local dir="$LAUNCH_CWD"
        if [ -n "$STEAM_APPID" ] && [ "$(cat "$dir/steam_appid.txt" 2>/dev/null | tr -d '\r\n ')" != "$STEAM_APPID" ]; then
            printf '%s' "$STEAM_APPID" >"$dir/steam_appid.txt" && log "wrote $dir/steam_appid.txt"
        fi
        [ "$n" -gt 0 ] && [ "$stagger" != 0 ] && { log "start: waiting ${stagger}s before the next instance"; sleep "$stagger"; }
        n=$((n + 1))
        local pid
        pid="$(L_APPID="$STEAM_APPID" proc_start "$LAUNCH_EXE" "$LAUNCH_CWD" "$LAUNCH_ARGS" | tail -n1 | tr -d '\r ')"
        if ! [[ "$pid" =~ ^[0-9]+$ ]]; then
            res_add "$name" "failed" "" "could not start the game"
            failed=1
            continue
        fi
        mkdir -p "$STATE/pids"
        printf '%s\n' "$pid" >"$STATE/pids/$name.pid"
        sleep 3
        if [ -n "$(inst_pids "$name")" ]; then
            res_add "$name" "started" "$pid"
            started=$((started + 1))
            log "started $name pid $pid"
        else
            # Steam may relaunch the game under another process; the command line match above is what counts.
            res_add "$name" "started?" "$pid" "process $pid is gone after 3 s (Steam relaunch? check the game)"
            failed=1
            log "WARNING: $name pid $pid not found 3 s after start"
        fi
    done < <(targets "$target")
    ACT_OK=$((failed == 0)); ACT_MSG="$started started"; ACT_DATA="{\"instances\":[$RES_ITEMS]}"
}

act_stop() { # target grace
    local target=$1 grace=$2 name waited=0 failed=0
    [ "$grace" = "-" ] && grace=$STOP_GRACE_SECONDS
    RES_ITEMS=""
    local running=()
    while read -r name; do
        if [ -n "$(inst_pids "$name")" ]; then running+=("$name"); else res_add "$name" "not running"; rm -f "$STATE/pids/$name.pid"; fi
    done < <(targets "$target")
    # Give them $grace seconds to quit by themselves (the daemon sent game/quit through the plugin before this command).
    while [ "${#running[@]}" -gt 0 ] && [ "$waited" -lt "$grace" ]; do
        local still=()
        for name in "${running[@]}"; do [ -n "$(inst_pids "$name")" ] && still+=("$name") || { res_add "$name" "exited"; rm -f "$STATE/pids/$name.pid"; log "$name exited by itself"; }; done
        running=("${still[@]+"${still[@]}"}")
        [ "${#running[@]}" -eq 0 ] && break
        sleep 2
        waited=$((waited + 2))
    done
    for name in "${running[@]+"${running[@]}"}"; do
        local pid killed=0
        for pid in $(inst_pids "$name" | cut -f1); do proc_kill "$pid" && killed=1; done
        sleep 1
        if [ -z "$(inst_pids "$name")" ]; then
            res_add "$name" "killed" "" "did not quit within ${grace}s"
            log "$name did not quit within ${grace}s: killed"
            rm -f "$STATE/pids/$name.pid"
        else
            res_add "$name" "failed" "" "still running after kill"
            failed=1
        fi
    done
    ACT_OK=$((failed == 0)); ACT_MSG="stop done"; ACT_DATA="{\"instances\":[$RES_ITEMS]}"
}

act_kill() { # target
    local name failed=0
    RES_ITEMS=""
    while read -r name; do
        local pid any=0
        for pid in $(inst_pids "$name" | cut -f1); do any=1; proc_kill "$pid"; done
        if [ "$any" = 0 ]; then res_add "$name" "not running"; continue; fi
        sleep 1
        if [ -z "$(inst_pids "$name")" ]; then
            res_add "$name" "killed"
            rm -f "$STATE/pids/$name.pid"
            log "killed $name"
        else
            res_add "$name" "failed" "" "still running after kill"
            failed=1
        fi
    done < <(targets "$1")
    ACT_OK=$((failed == 0)); ACT_MSG="kill done"; ACT_DATA="{\"instances\":[$RES_ITEMS]}"
}

# --- zip handling (unzip if the Git Bash install has it, else PowerShell/.NET) ---
zip_list() {
    if command -v unzip >/dev/null 2>&1; then unzip -Z1 "$1"; else L_ZIP="$(to_win "$1")" ps_run zip.ps1 list; fi
}
zip_has_links() {
    command -v unzip >/dev/null 2>&1 && unzip -Z "$1" 2>/dev/null | grep -q '^l'
}
zip_extract() {
    if command -v unzip >/dev/null 2>&1; then unzip -q -o "$1" -d "$2"; else L_ZIP="$(to_win "$1")" L_DEST="$(to_win "$2")" ps_run zip.ps1 extract; fi
}

# Every entry must be BepInEx/, BepInEx/plugins/ or inside BepInEx/plugins/SSMP/ or BepInEx/plugins/SSMPTestHarness/ with plain
# path components (no .., ., absolute paths, backslashes, drive letters).
zip_entries_ok() { # listfile ; sets BAD_ENTRY
    local e has_ssmp=0 has_h=0
    while IFS= read -r e; do
        e="${e%$'\r'}"
        [ -n "$e" ] || continue
        case "$e" in
            BepInEx/ | BepInEx/plugins/) continue ;;
        esac
        if ! [[ "$e" =~ ^BepInEx/plugins/(SSMP|SSMPTestHarness)/([A-Za-z0-9._+-]+/?)*$ ]]; then BAD_ENTRY="$e"; return 1; fi
        case "/$e" in */../* | */./* | *//*) BAD_ENTRY="$e"; return 1 ;; esac
        case "$e" in
            BepInEx/plugins/SSMP/?*[!/]) has_ssmp=1 ;;
            BepInEx/plugins/SSMPTestHarness/?*[!/]) has_h=1 ;;
        esac
    done <"$1"
    [ "$has_ssmp" = 1 ] && [ "$has_h" = 1 ] || { BAD_ENTRY="(kit lacks files for SSMP and/or SSMPTestHarness)"; return 1; }
    return 0
}

sha_of() { sha256sum "$1" | cut -d' ' -f1; }

plugin_summary() { # root dir (unix) [profile name] -> json object text
    local gd=$1 prof=${2:-default} kit="" ssmp="" harness="" f
    [ -f "$gd/BepInEx/plugins/.ssmp-test-kit" ] && kit="$(head -n1 "$gd/BepInEx/plugins/.ssmp-test-kit" | tr -d '\r')"
    f="$gd/BepInEx/plugins/SSMP/SSMP.dll"
    [ -f "$f" ] && ssmp="$(sha_of "$f" | cut -c1-12) $(stat -c %s "$f")B"
    f="$gd/BepInEx/plugins/SSMPTestHarness/SSMPTestHarness.dll"
    [ -f "$f" ] && harness="$(sha_of "$f" | cut -c1-12) $(stat -c %s "$f")B"
    printf '{"profile":"%s","gameDir":"%s","kit":%s,"ssmp":%s,"harness":%s}' "$(jesc "$prof")" "$(jesc "$gd")" \
        "$([ -n "$kit" ] && printf '"%s"' "$(jesc "$kit")" || printf null)" \
        "$([ -n "$ssmp" ] && printf '"%s"' "$ssmp" || printf null)" \
        "$([ -n "$harness" ] && printf '"%s"' "$harness" || printf null)"
}

# "profile<TAB>root dir" per profile (or per distinct game dir without profiles), optionally only profile $1 (or all).
root_units() {
    local want=${1:-all} name
    if [ "${#PROF_NAMES[@]}" -gt 0 ]; then
        for name in "${PROF_NAMES[@]}"; do
            if [ "$want" = all ] || [ "$want" = "$name" ]; then printf '%s\t%s\n' "$name" "$(to_unix "${PROF_DIR[$name]}")"; fi
        done
    elif [ "$want" = all ] || [ "$want" = default ]; then
        for name in "${INST_NAMES[@]}"; do printf 'default\t%s\n' "$(to_unix "${INST_DIR[$name]}")"; done | awk '!s[$0]++'
    fi
}

# The instances that use profile $1 (all = every instance).
profile_instances() {
    local name
    for name in "${INST_NAMES[@]}"; do if [ "$1" = all ] || [ "${INST_PROFILE[$name]}" = "$1" ]; then echo "$name"; fi; done
}

act_deploy() { # kit sha size profile
    local kit=$1 sha=$2 size=$3 profile=${4:--} name
    [ "$profile" = "-" ] && profile=all
    if [ -z "$(root_units "$profile")" ]; then ACT_OK=0; ACT_MSG="unknown profile '$profile' (configured: ${PROF_NAMES[*]:-default})"; ACT_DATA=null; return; fi
    # 1. never touch files of a running game: only instances that use THIS profile matter ...
    for name in $(profile_instances "$profile"); do
        if [ -n "$(inst_pids "$name")" ]; then ACT_OK=0; ACT_MSG="refusing to deploy to profile '$profile': instance '$name' is running (stop it first)"; ACT_DATA=null; return; fi
    done
    # ... plus game processes that no configured instance accounts for (cannot tell which profile they use).
    local exe known unknown
    for exe in $(for name in "${INST_NAMES[@]}"; do echo "${INST_EXE[$name]// /@}"; done | sort -u); do
        exe="${exe//@/ }"
        known="$(for name in "${INST_NAMES[@]}"; do [ "${INST_EXE[$name]}" = "$exe" ] && inst_pids "$name" | cut -f1; done | sort -u)"
        unknown="$(proc_find "$exe" | cut -f1 | sort -u | grep -vxF -f <(printf '%s\n' "$known" "-") || true)"
        if [ -n "$unknown" ]; then ACT_OK=0; ACT_MSG="refusing to deploy: '$exe' (pid ${unknown//$'\n'/,}) is running without a configured --harness-instance (started by hand? stop it)"; ACT_DATA=null; return; fi
    done
    [ "$kit" != "-" ] && [ "$sha" != "-" ] || { ACT_OK=0; ACT_MSG="deploy needs kit and sha256"; ACT_DATA=null; return; }
    # 2. download + verify
    mkdir -p "$STATE/downloads" "$STATE/stage"
    local zip="$STATE/downloads/$kit" code
    rm -f "$zip" "$zip.part"
    log "deploy: downloading $kit"
    code="$(http "$zip.part" --max-time 1800 "$BASE/kit/$kit")"
    if [ "$code" != 200 ]; then rm -f "$zip.part"; ACT_OK=0; ACT_MSG="download failed (HTTP $code)"; ACT_DATA=null; return; fi
    mv "$zip.part" "$zip"
    local got
    got="$(sha_of "$zip")"
    if [ "$got" != "$sha" ]; then rm -f "$zip"; ACT_OK=0; ACT_MSG="sha256 mismatch (expected ${sha:0:16}..., got ${got:0:16}...): nothing installed"; ACT_DATA=null; return; fi
    if [ "$size" != "-" ] && [ "$(stat -c %s "$zip")" != "$size" ]; then rm -f "$zip"; ACT_OK=0; ACT_MSG="size mismatch: nothing installed"; ACT_DATA=null; return; fi
    # 3. validate every entry before extracting anything
    zip_list "$zip" >"$STATE/tmp/entries.txt"
    BAD_ENTRY=""
    if ! zip_entries_ok "$STATE/tmp/entries.txt"; then rm -f "$zip"; ACT_OK=0; ACT_MSG="kit rejected: unexpected entry '$BAD_ENTRY' (only BepInEx/plugins/SSMP*/ allowed)"; ACT_DATA=null; log "$ACT_MSG"; return; fi
    if zip_has_links "$zip"; then rm -f "$zip"; ACT_OK=0; ACT_MSG="kit rejected: contains symbolic links"; ACT_DATA=null; return; fi
    local stage="$STATE/stage/$kit.d"
    rm -rf "$stage"
    mkdir -p "$stage"
    zip_extract "$zip" "$stage" || { rm -rf "$stage" "$zip"; ACT_OK=0; ACT_MSG="extraction failed"; ACT_DATA=null; return; }
    # Belt and braces: what really landed on disk must be inside the two plugin folders, with no symlinks.
    local f rel
    while IFS= read -r -d '' f; do
        rel="${f#"$stage"/}"
        if ! [[ "$rel" =~ ^BepInEx(/plugins(/(SSMP|SSMPTestHarness)(/.*)?)?)?$ ]] || [ -L "$f" ]; then
            rm -rf "$stage" "$zip"; ACT_OK=0; ACT_MSG="kit rejected after extraction: unexpected path '$rel'"; ACT_DATA=null; log "$ACT_MSG"; return
        fi
    done < <(find "$stage" -mindepth 1 -print0)
    # 4. per game dir: back up, replace the two folders, verify, roll back on failure
    local gd gname key ts bk installed="" err=0
    ts="$(date +%Y%m%d-%H%M%S)"
    while IFS=$'\t' read -r gname gd; do
        if [ ! -d "$gd/BepInEx/plugins" ]; then log "deploy: $gd has no BepInEx/plugins: skipped"; installed+="${installed:+,}{\"gameDir\":\"$(jesc "$gd")\",\"error\":\"BepInEx/plugins not found\"}"; err=1; continue; fi
        key="$(printf '%s' "$gd" | sha256sum | cut -c1-8)"
        bk="$STATE/backups/$key/$ts"
        mkdir -p "$bk"
        local d
        for d in SSMP SSMPTestHarness; do [ -d "$gd/BepInEx/plugins/$d" ] && cp -a "$gd/BepInEx/plugins/$d" "$bk/"; done
        for d in $(ls -1 "$STATE/backups/$key" 2>/dev/null | grep -E '^[0-9]{8}-[0-9]{6}$' | sort | head -n -3); do rm -rf "${STATE:?}/backups/$key/$d"; done
        rm -rf "$gd/BepInEx/plugins/SSMP" "$gd/BepInEx/plugins/SSMPTestHarness"
        if cp -a "$stage/BepInEx/plugins/SSMP" "$gd/BepInEx/plugins/" && cp -a "$stage/BepInEx/plugins/SSMPTestHarness" "$gd/BepInEx/plugins/" &&
            [ -f "$gd/BepInEx/plugins/SSMP/SSMP.dll" ] && [ -f "$gd/BepInEx/plugins/SSMPTestHarness/SSMPTestHarness.dll" ]; then
            printf '%s\nsha256 %s\ninstalled %s\n' "${kit%.zip}" "$sha" "$(date '+%Y-%m-%d %H:%M:%S')" >"$gd/BepInEx/plugins/.ssmp-test-kit"
            log "deploy: installed $kit into $gd (backup $bk)"
        else
            log "deploy: copy into $gd failed, restoring the backup"
            rm -rf "$gd/BepInEx/plugins/SSMP" "$gd/BepInEx/plugins/SSMPTestHarness"
            for d in SSMP SSMPTestHarness; do [ -d "$bk/$d" ] && cp -a "$bk/$d" "$gd/BepInEx/plugins/"; done
            err=1
        fi
        installed+="${installed:+,}$(plugin_summary "$gd" "$gname")"
    done < <(root_units "$profile")
    rm -rf "$stage" "$zip"
    if [ "$err" = 0 ]; then ACT_OK=1; ACT_MSG="installed ${kit%.zip}"; else ACT_OK=0; ACT_MSG="install failed in at least one game dir (backups restored)"; fi
    ACT_DATA="{\"installed\":[$installed]}"
}

status_json() {
    local name items="" plugins="" gd pids up first
    for name in "${INST_NAMES[@]}"; do
        pids="" up=0
        while IFS=$'\t' read -r p u; do [ -n "$p" ] && { pids+="${pids:+,}$p"; up=$u; }; done < <(inst_pids "$name")
        items+="${items:+,}{\"name\":\"$(jesc "$name")\",\"profile\":\"$(jesc "${INST_PROFILE[$name]}")\",\"running\":$([ -n "$pids" ] && echo true || echo false),\"pids\":[$pids],\"uptimeSec\":$up,\"gameDir\":\"$(jesc "${INST_DIR[$name]}")\",\"exe\":\"$(jesc "${INST_EXE[$name]}")\"}"
    done
    local gname
    while IFS=$'\t' read -r gname gd; do plugins+="${plugins:+,}$(plugin_summary "$gd" "$gname")"; done < <(root_units all)
    printf '{"version":"%s","machine":"%s","pcId":"%s","platform":"%s","instances":[%s],"plugins":[%s]}' \
        "$SCRIPT_VERSION" "$MACHINE" "$PC_ID" "$PLATFORM" "$items" "$plugins"
}

# Reads the command line of a running game (any instance name, none required) and stores it as the launch template.
act_capture() {
    local exe out texe targs found=0 name
    ACT_DATA=null
    for name in "${INST_NAMES[@]}"; do exe="${INST_EXE[$name]}"; break; done
    out="$(proc_capture "$exe")"
    texe="$(sed -n 's/^EXE=//p' <<<"$out" | head -n1)"
    targs="$(sed -n 's/^ARGS=//p' <<<"$out" | head -n1)"
    if [ -z "$texe" ]; then
        ACT_OK=0; ACT_MSG="no running '$exe' found: start the game the way you normally do (Gale, Steam, ...) and capture again"
        return
    fi
    local tprof
    tprof="$(profile_in_args "$targs")"
    {
        printf 'EXE=%s\nARGS=%s\nPROFILE=%s\nCAPTURED=%s\n' "$texe" "$targs" "$tprof" "$(date '+%Y-%m-%d %H:%M:%S')"
    } >"$TEMPLATE_FILE"
    ACT_OK=1
    ACT_MSG="captured launch template: $texe (profile in the command: ${tprof:-none found}; start re-targets it per instance) ${targs:+(args: ${targs:0:300})}"
    log "capture: $ACT_MSG"
}

act_status() { ACT_OK=1; ACT_MSG="status"; ACT_DATA="$(status_json)"; }

act_self_update() { # sha size
    if [ "${ALLOW_SELF_UPDATE:-0}" != 1 ]; then ACT_MSG="rejected: self-update is off (ALLOW_SELF_UPDATE=1 in launcher.conf enables it)"; return; fi
    local sha=$1 size=$2 new="$STATE/downloads/ssmp-launcher.sh.new" code
    mkdir -p "$STATE/downloads"
    rm -f "$new"
    code="$(http "$new" --max-time 120 "$BASE/script")"
    if [ "$code" != 200 ]; then ACT_OK=0; ACT_MSG="download failed (HTTP $code)"; ACT_DATA=null; return; fi
    [ "$sha" != "-" ] && [ "$(sha_of "$new")" = "$sha" ] || { rm -f "$new"; ACT_OK=0; ACT_MSG="sha256 mismatch: not updated"; ACT_DATA=null; return; }
    [ "$size" = "-" ] || [ "$(stat -c %s "$new")" = "$size" ] || { rm -f "$new"; ACT_OK=0; ACT_MSG="size mismatch: not updated"; ACT_DATA=null; return; }
    if [ "$(head -n1 "$new" | tr -d '\r')" != '#!/usr/bin/env bash' ] || ! grep -q '^SCRIPT_VERSION="' "$new" || ! bash -n "$new" 2>/dev/null; then
        rm -f "$new"; ACT_OK=0; ACT_MSG="downloaded script failed the sanity checks: not updated"; ACT_DATA=null; return
    fi
    local newver
    newver="$(sed -n 's/^SCRIPT_VERSION="\([^"]*\)".*/\1/p' "$new" | head -n1)"
    if [ "$(sha_of "$new")" = "$(sha_of "$SCRIPT_PATH")" ]; then rm -f "$new"; ACT_OK=1; ACT_MSG="already up to date ($SCRIPT_VERSION)"; ACT_DATA=null; return; fi
    cp -f "$SCRIPT_PATH" "$SCRIPT_PATH.bak"
    # Overwrite in place (this script was parsed completely before main ran) and restart into the new copy after reporting.
    cat "$new" >"$SCRIPT_PATH" || { cp -f "$SCRIPT_PATH.bak" "$SCRIPT_PATH"; ACT_OK=0; ACT_MSG="could not write the script"; ACT_DATA=null; return; }
    rm -f "$new"
    RESTART_AFTER_RESULT=1
    ACT_OK=1; ACT_MSG="updated $SCRIPT_VERSION -> $newver, restarting"; ACT_DATA=null
    log "self-update: $ACT_MSG (backup: $SCRIPT_PATH.bak)"
}

# ------------------------------------------------------------------------------------------------------------------------
# command dispatch
# ------------------------------------------------------------------------------------------------------------------------
RESTART_AFTER_RESULT=0

send_result() { # id
    local f="$STATE/tmp/result.json"
    printf '{"id":"%s","ok":%s,"message":"%s","data":%s,"status":%s}' "$1" "$([ "$ACT_OK" = 1 ] && echo true || echo false)" "$(jesc "$ACT_MSG")" "$ACT_DATA" "$(status_json)" >"$f"
    local code attempt
    for attempt in 1 2 3; do
        code="$(post_json "result?pc=$PC_ID" "$f")"
        [ "$code" = 200 ] && return 0
        log "result post failed (HTTP $code), retry $attempt"
        sleep 3
    done
    return 1
}

handle_command() { # the CMD line
    local _ id action inst grace stagger kit sha size profile
    read -r _ id action inst grace stagger kit sha size profile <<<"$1"
    profile="${profile:--}"
    if ! [[ "$id" =~ ^[0-9a-f]{16}$ ]]; then log "ignoring command with bad id"; return; fi
    local bad=""
    [[ "$inst" =~ ^(-|all|[A-Za-z0-9][A-Za-z0-9._-]{0,31})$ ]] || bad="instance"
    [[ "$grace" =~ ^(-|[0-9]{1,3})$ ]] || bad="grace"
    [[ "$stagger" =~ ^(-|[0-9]{1,3})$ ]] || bad="stagger"
    [[ "$kit" =~ ^(-|ssmp-test-kit-([0-9a-f]+-[0-9a-f]+|latest)\.zip|ssmp-launcher\.sh)$ ]] || bad="kit"
    [[ "$sha" =~ ^(-|[0-9a-f]{64})$ ]] || bad="sha256"
    [[ "$size" =~ ^(-|[0-9]{1,12})$ ]] || bad="size"
    [[ "$profile" =~ ^(-|all|[A-Za-z0-9][A-Za-z0-9._-]{0,31})$ ]] || bad="profile"
    ACT_OK=0 ACT_DATA=null
    if [ -n "$bad" ]; then
        ACT_MSG="rejected: invalid $bad field"
    else
        log "command $id: $action ${inst}${kit:+ $kit}"
        case "$action" in
            start | stop | kill)
                if [ "$inst" != all ] && ! is_instance "$inst"; then
                    ACT_MSG="rejected: unknown instance '$inst' (configured: ${INST_NAMES[*]})"
                else
                    case "$action" in
                        start) act_start "$inst" "$stagger" ;;
                        stop) act_stop "$inst" "$grace" ;;
                        kill) act_kill "$inst" ;;
                    esac
                fi
                ;;
            deploy) act_deploy "$kit" "$sha" "$size" "$profile" ;;
            status) act_status ;;
            capture-launch) act_capture ;;
            self-update) act_self_update "$sha" "$size" ;;
            *) ACT_MSG="rejected: action '$action' is not allowed" ;;
        esac
    fi
    log "command $id -> $([ "$ACT_OK" = 1 ] && echo ok || echo FAILED): $ACT_MSG"
    send_result "$id"
    if [ "$RESTART_AFTER_RESULT" = 1 ]; then
        log "restarting into the updated script"
        release_lock
        exec bash "$SCRIPT_PATH" "${ORIG_ARGS[@]+"${ORIG_ARGS[@]}"}"
    fi
}

# ------------------------------------------------------------------------------------------------------------------------
# main loop
# ------------------------------------------------------------------------------------------------------------------------
LOCKDIR=""
acquire_lock() {
    LOCKDIR="$STATE/lock"
    if ! mkdir "$LOCKDIR" 2>/dev/null; then
        local old
        old="$(cat "$LOCKDIR/pid" 2>/dev/null)"
        if [[ "$old" =~ ^[0-9]+$ ]] && kill -0 "$old" 2>/dev/null; then die "another launcher is already running (pid $old)"; fi
        log "removing stale lock (pid ${old:-?})"
        rm -rf "$LOCKDIR"
        mkdir "$LOCKDIR" || die "cannot create $LOCKDIR"
    fi
    echo $$ >"$LOCKDIR/pid"
}
release_lock() { [ -n "$LOCKDIR" ] && [ "$(cat "$LOCKDIR/pid" 2>/dev/null)" = "$$" ] && rm -rf "$LOCKDIR"; }

on_signal() { log "interrupted: exiting (running games are left alone)"; exit 130; }
on_exit() { release_lock; rm -f "$STATE/tmp/"* 2>/dev/null; }

post_status() {
    status_json >"$STATE/tmp/status.json"
    local code
    code="$(post_json "status?pc=$PC_ID" "$STATE/tmp/status.json")"
    [ "$code" = 200 ] || log "status post failed (HTTP $code)"
}

usage() { sed -n '2,18p' "$SCRIPT_PATH" | sed 's/^# \{0,1\}//'; }

main() {
    local once=0 show_status=0 capture=1
    capture=0
    for a in "$@"; do
        case "$a" in
            --once) once=1 ;;
            --status) show_status=1 ;;
            capture) capture=1 ;;
            --version) echo "$SCRIPT_VERSION"; return 0 ;;
            -h | --help) usage; return 0 ;;
            *) echo "unknown argument: $a" >&2; return 2 ;;
        esac
    done
    detect_platform
    mkdir -p "$STATE/tmp" "$STATE/pids"
    if [ -f "$LOG" ] && [ "$(stat -c %s "$LOG" 2>/dev/null || echo 0)" -gt 2097152 ]; then mv -f "$LOG" "$LOG.1"; fi
    load_config
    init_http
    [ "$PLATFORM" = windows ] && write_ps_helpers
    if [ "$show_status" = 1 ]; then status_json; echo; return 0; fi
    if [ "$capture" = 1 ]; then
        act_capture
        echo "$ACT_MSG"
        [ "$ACT_OK" = 1 ] && echo "saved to $TEMPLATE_FILE; 'start' now replays it with --harness-instance=<name>"
        [ "$ACT_OK" = 1 ]
        return $?
    fi
    acquire_lock
    trap on_signal INT TERM
    trap on_exit EXIT
    log "launcher $SCRIPT_VERSION started: pc '$PC_ID', server $SERVER_URL, ${#INST_NAMES[@]} instance(s): ${INST_NAMES[*]}, platform $PLATFORM"
    post_status
    local fails=0 last_status=$SECONDS code line
    while true; do
        code="$(http "$STATE/tmp/poll.txt" --max-time 55 "$BASE/poll?pc=$PC_ID&wait=${POLL_WAIT:-25}&v=$SCRIPT_VERSION&machine=$MACHINE")"
        if [ "$code" = 200 ]; then
            fails=0
            while IFS= read -r line; do
                line="${line%$'\r'}"
                case "$line" in
                    OK\ scriptVersion=*)
                        local sv="${line#OK scriptVersion=}"
                        [ "$sv" != "$SCRIPT_VERSION" ] && [ "$sv" != unknown ] && [ "${LAST_SV_NOTE:-}" != "$sv" ] && { log "server has launcher script $sv (this is $SCRIPT_VERSION): 'harness pc self-update' updates it"; LAST_SV_NOTE=$sv; } ;;
                    CMD\ *) handle_command "$line" ;;
                esac
            done <"$STATE/tmp/poll.txt"
            if [ $((SECONDS - last_status)) -ge 60 ]; then post_status; last_status=$SECONDS; fi
        else
            fails=$((fails + 1))
            local wait=$((fails < 6 ? 5 * fails : 30))
            case "$code" in
                401) log "server says unauthorized: LAUNCHER_TOKEN is wrong or was rotated (retrying in 60 s)"; wait=60 ;;
                503) log "server: launcher support is disabled (no launcher token on the server); retrying in 60 s"; wait=60 ;;
                000) log "cannot reach $SERVER_URL (check network, CA_CERT); retrying in ${wait}s" ;;
                *) log "poll failed: HTTP $code; retrying in ${wait}s" ;;
            esac
            [ "$once" = 1 ] && return 1
            sleep "$wait"
            continue
        fi
        [ "$once" = 1 ] && return 0
    done
}

main "$@"; exit $?
