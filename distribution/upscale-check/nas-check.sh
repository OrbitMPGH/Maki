#!/bin/bash
# Runs Maki's upscaling checks (Maki.Api --upscale-check) against an image, one container per mode, and packs every
# result into one tar.gz. It never touches a running Maki or its config: each run makes its own folder under
# <work-dir> (run-<time>-<random>), binds only its config/ to the container's /config, deletes that at the end
# (KEEP_STATE=1 keeps it), and mounts the pages read-only for the modes that read them.
#
# Usage: bash nas-check.sh <image> <work-dir> [<pages> [mode ...]]
#   <image>     the image to test, such as ghcr.io/orbitmpgh/maki:<tag>
#   <work-dir>  a new or empty folder, or one this script made before (about 1.5 GB free while it runs)
#   <pages>     a folder of pages or .cbz files, an image or a .cbz; "-" for the built-in sample page
#   mode        runtime runtime-offline runtime-update devices compare bench lifecycle mixed calibrate
#               (default: all of them, in that order)
# Example: bash nas-check.sh ghcr.io/orbitmpgh/maki:gpu-test /mnt/user/appdata/maki-check "/mnt/user/manga/Some Series"
# Run it under tmux, screen or nohup, so a closed terminal does not end it halfway.
#
# Safety settings (environment variables):
#   MEM=3g            container memory cap, no swap: digits then g or m, 256m to 64g and below the host's RAM
#   MIN_FREE_MB=3072  refuses to start below MEM plus this much available host RAM; the watchdog kills a mode below it
#   MAX_MINUTES=30    the watchdog kills a mode that runs longer than this (1 to 1440); the check stops itself first
#   CPUS=<nproc - 2>  container CPU limit; 0 leaves only the low CPU share (a limit keeps OpenVINO from pinning)
#   THREADS=8         upscale threads inside the checks (1 to 256)
#   MAX_PAGES=6       pages taken from <pages> (1 to 1000)
#   DOCKER=docker     the docker command
set -u

usage() { sed -n '7,14p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
die() { echo "error: $*" >&2; exit 2; }

IMAGE="${1:-}"
WORK="${2:-}"
[ -n "$IMAGE" ] && [ -n "$WORK" ] || usage
PAGES="${3:--}"
shift $(( $# < 3 ? $# : 3 ))

ALL_MODES=(runtime runtime-offline runtime-update devices compare bench lifecycle mixed calibrate)
GPU_MODES=" runtime runtime-update devices compare bench lifecycle mixed "
PAGE_MODES=" compare bench lifecycle "
if [ $# -eq 0 ]; then
  MODES=("${ALL_MODES[@]}")
else
  MODES=("$@")
  for mode in "${MODES[@]}"; do
    case " ${ALL_MODES[*]} " in *" $mode "*) ;; *) echo "error: unknown mode $mode"; usage ;; esac
  done
fi

# ---- settings, checked before anything is touched ----

MEM="${MEM:-3g}"
MIN_FREE_MB="${MIN_FREE_MB:-3072}"
MAX_MINUTES="${MAX_MINUTES:-30}"
THREADS="${THREADS:-8}"
MAX_PAGES="${MAX_PAGES:-6}"
DOCKER="${DOCKER:-docker}"
CPU_COUNT=$(nproc)
CPUS="${CPUS:-$(( CPU_COUNT > 3 ? CPU_COUNT - 2 : 1 ))}"

# A whole number without leading zeros (bash reads 08 as octal) within <min> and <max>.
number() {
  local name="$1" value="$2" min="$3" max="$4"
  if ! [[ "$value" =~ ^(0|[1-9][0-9]{0,8})$ ]] || [ "$value" -lt "$min" ] || [ "$value" -gt "$max" ]; then
    die "$name must be a whole number from $min to $max, not '$value'"
  fi
}

host_mb=0
while read -r key value _; do
  if [ "$key" = "MemTotal:" ]; then host_mb=$(( value / 1024 )); break; fi
done < /proc/meminfo

[[ "$MEM" =~ ^[1-9][0-9]{0,5}[gGmM]$ ]] || die "MEM must be digits then g or m, such as MEM=3g, not '$MEM'"
case "$MEM" in
  *[gG]) MEM_MB=$(( ${MEM%[gG]} * 1024 )) ;;
  *) MEM_MB=${MEM%[mM]} ;;
esac
[ "$MEM_MB" -ge 256 ] && [ "$MEM_MB" -le 65536 ] || die "MEM must be from 256m to 64g, not $MEM"
[ "$MEM_MB" -lt "$host_mb" ] || die "MEM ($MEM_MB MB) must be below the host's RAM ($host_mb MB)"
number MIN_FREE_MB "$MIN_FREE_MB" 256 1048576
number MAX_MINUTES "$MAX_MINUTES" 1 1440
number THREADS "$THREADS" 1 256
number MAX_PAGES "$MAX_PAGES" 1 1000
number CPUS "$CPUS" 0 "$CPU_COUNT"

command -v realpath >/dev/null 2>&1 || die "realpath is missing"
command -v flock >/dev/null 2>&1 || die "flock is missing"
command -v timeout >/dev/null 2>&1 || die "timeout is missing"

if [ "$PAGES" != "-" ]; then
  resolved="$(realpath -e -- "$PAGES" 2>/dev/null)" || die "$PAGES does not exist"
  PAGES="$resolved"
fi

# ---- one run per host ----

# The lock is host-wide, whatever the work folder: two runs would share the host's memory. Its descriptor (9) is
# closed in every background job and child command, so nothing left behind can hold it.
LOCK=/var/lock/maki-nas-check.lock
if ! ( : >> "$LOCK" ) 2>/dev/null; then
  LOCK=/tmp/maki-nas-check.lock
fi
exec 9>> "$LOCK" || die "cannot open $LOCK"
if ! flock -n 9; then
  echo "error: another nas-check.sh is running on this host (lock $LOCK)"; exit 1
fi

# ---- the work folder ----

MARKER_NAME=.maki-nas-check
mkdir -p -- "$WORK" || exit 1
WORK="$(realpath -e -- "$WORK")" || exit 1
[ "$WORK" != / ] || die "the work folder cannot be /"
if [ ! -f "$WORK/$MARKER_NAME" ] && [ -n "$(ls -A -- "$WORK")" ]; then
  die "$WORK is not empty and was not made by nas-check.sh (it has no $MARKER_NAME). Give a new or empty folder."
fi
echo "Made by nas-check.sh. Each run-* folder holds one run's results." > "$WORK/$MARKER_NAME" || exit 1

avail_mb() {
  local key value
  while read -r key value _; do
    if [ "$key" = "MemAvailable:" ]; then echo $(( value / 1024 )); return; fi
  done < /proc/meminfo
}

# The GPU driver can allocate host RAM outside the container's cap, so ask for headroom on top of it.
NEED=$(( MEM_MB + MIN_FREE_MB ))
preflight() {
  local avail
  avail=$(avail_mb)
  echo "== host memory: ${avail} MB available, need ${NEED} MB (MEM ${MEM_MB} + MIN_FREE_MB ${MIN_FREE_MB})"
  if [ "$avail" -lt "$NEED" ]; then
    echo "error: not enough free RAM to run safely. Stop something first, or lower MEM."
    return 1
  fi
}

# ---- signals and cleanup ----

STOPPING=0
SIGNAL=""
NAMES=()      # every container name this invocation started
CURRENT_ID=""
WATCH=""
FOLLOW=""
TAIL=""
RUN=""
OUT=""

# Ends this invocation's containers, never anyone else's, with every Docker call bounded.
kill_ours() {
  local name
  for name in "${NAMES[@]}"; do
    timeout 20 "$DOCKER" kill "$name" >/dev/null 2>&1 9>&-
  done
}

on_signal() {
  [ "$STOPPING" = 1 ] && return
  STOPPING=1
  SIGNAL="$1"
  # A closed terminal (HUP) would fail every later write; the rest goes to a file in the results.
  if [ "$1" = HUP ] && [ -n "$OUT" ]; then
    exec >> "$OUT/after-hangup.txt" 2>&1
  fi
  echo
  echo "== stopping: SIG$1"
  kill_ours
}
trap 'on_signal TERM' TERM
trap 'on_signal INT' INT
trap 'on_signal HUP' HUP

cleanup() {
  local job name
  for job in "$WATCH" "$FOLLOW" "$TAIL"; do
    [ -n "$job" ] && kill "$job" 2>/dev/null
  done
  for name in "${NAMES[@]}"; do
    timeout 30 "$DOCKER" rm -f -v "$name" >/dev/null 2>&1 9>&-
  done
}
trap cleanup EXIT

# Runs a command in the background and waits for it in a way a signal can interrupt (bash defers a trap until a
# foreground command ends). Returns its exit code, or 130 once the run is stopping.
bg_wait() {
  "$@" 9>&- &
  local job=$! code
  while :; do
    wait "$job"
    code=$?
    if [ "$STOPPING" = 1 ]; then
      kill "$job" 2>/dev/null
      wait "$job" 2>/dev/null
      return 130
    fi
    kill -0 "$job" 2>/dev/null || return "$code"
  done
}

preflight || exit 1
if ! timeout 60 "$DOCKER" image inspect "$IMAGE" >/dev/null 2>&1 9>&-; then
  bg_wait "$DOCKER" pull "$IMAGE" || exit 1
  preflight || exit 1
fi

# nice wraps the image's own entrypoint, so its PUID and render-group handling still runs.
mapfile -t ENTRY < <(timeout 60 "$DOCKER" image inspect -f '{{range .Config.Entrypoint}}{{println .}}{{end}}' "$IMAGE" 9>&- | sed '/^$/d')
[ "${#ENTRY[@]}" -gt 0 ] || ENTRY=(/entrypoint.sh)

STAMP="$(date +%Y%m%d-%H%M%S)"
RUN="$(mktemp -d -- "$WORK/run-$STAMP-XXXXXX")" || exit 1
STATE="$RUN/config"
OUT="$RUN/results"
STATUS="$OUT/status.txt"
mkdir -- "$STATE" "$OUT" || exit 1
{
  echo "image: $IMAGE ($(timeout 60 "$DOCKER" image inspect -f '{{.Id}}' "$IMAGE" 2>/dev/null 9>&-))"
  echo "pages: $PAGES"
  echo "modes: ${MODES[*]}"
  echo "MEM=$MEM MIN_FREE_MB=$MIN_FREE_MB MAX_MINUTES=$MAX_MINUTES CPUS=$CPUS THREADS=$THREADS MAX_PAGES=$MAX_PAGES"
  echo "host: $(uname -r), $CPU_COUNT CPUs, $host_mb MB"
  ls -l /dev/dri 2>&1
} > "$OUT/run.txt"

# A --mount value: CSV, so the source is quoted (a colon or comma in a path stays part of it).
bind_spec() {
  local source="${1//\"/\"\"}"
  printf 'type=bind,"source=%s",target=%s%s' "$source" "$2" "${3:+,readonly}"
}

# Whether this container's id names the cgroup of <pid> as this host sees it.
in_container() {
  local pid="$1" id="$2" line
  [[ "$pid" =~ ^[1-9][0-9]*$ ]] && [ -r "/proc/$pid/cgroup" ] || return 1
  while read -r line; do
    [[ "$line" == *"$id"* ]] && return 0
  done < "/proc/$pid/cgroup"
  return 1
}

# The watchdog for container <id> (<name>): kills it past MAX_MINUTES or under MIN_FREE_MB. It signals the PID
# directly only while that PID's cgroup names this container (never PID 0, which docker reports for an exited
# container, and never a Docker Desktop VM PID), else uses docker kill; every Docker call is bounded. It reads
# /proc with builtins.
watchdog() {
  local id="$1" name="$2" label="$3" pid direct=0 start=$SECONDS a reason state
  renice -n -5 -p $BASHPID >/dev/null 2>&1
  pid=$(timeout 10 "$DOCKER" inspect -f '{{.State.Pid}}' "$id" 2>/dev/null)
  in_container "$pid" "$id" && direct=1
  while true; do
    if [ "$direct" = 1 ]; then
      in_container "$pid" "$id" || break
    else
      state=$(timeout 10 "$DOCKER" inspect -f '{{.State.Running}}' "$id" 2>/dev/null)
      [ "$state" = false ] && break
    fi
    a=$(avail_mb)
    reason=""
    if [ "$a" -lt "$MIN_FREE_MB" ]; then
      reason="host RAM available fell to ${a} MB (limit ${MIN_FREE_MB} MB)"
    elif [ $(( SECONDS - start )) -ge $(( MAX_MINUTES * 60 )) ]; then
      reason="ran longer than ${MAX_MINUTES} minutes"
    fi
    if [ -n "$reason" ]; then
      if [ "$direct" = 1 ] && in_container "$pid" "$id"; then
        kill -9 "$pid" 2>/dev/null
      fi
      timeout 20 "$DOCKER" kill "$id" >/dev/null 2>&1
      echo "WATCHDOG: killed $label: $reason" > "$OUT/watchdog.txt"
      echo "WATCHDOG: killed $label: $reason" >&2
      break
    fi
    sleep 1
  done
}

# The check stops itself this long before the watchdog would, so it prints its summary.
MARGIN=$(( MAX_MINUTES * 6 ))
[ "$MARGIN" -lt 15 ] && MARGIN=15
[ "$MARGIN" -gt 60 ] && MARGIN=60

# One container for one mode (or one phase of it), with its own watchdog window. Returns the container's exit code,
# 137 when the watchdog killed it, 143 when the run was stopped.
run_container() {
  local label="$1" network="$2" pages="$3"
  shift 3
  local log="$OUT/$label.log" name="maki-nas-check-$$-$label"
  local args=(--name "$name" --memory="$MEM" --memory-swap="$MEM" --oom-score-adj=1000 --cpu-shares=256 --pids-limit=1024
    -e PUID=99 -e PGID=100 --mount "$(bind_spec "$STATE" /config)")
  [ "$CPUS" -gt 0 ] && args+=(--cpus="$CPUS")
  [ "$network" = none ] && args+=(--network none)
  [ "$pages" = 1 ] && args+=(--mount "$(bind_spec "$PAGES" /pages readonly)")
  if [ "${GPU:-0}" = 1 ] && [ -e /dev/dri ]; then
    args+=(--device /dev/dri)
  fi

  rm -f "$OUT/watchdog.txt"
  NAMES+=("$name")
  local deadline=$(( $(date +%s) + MAX_MINUTES * 60 - MARGIN ))
  CURRENT_ID=$(timeout 120 "$DOCKER" run -d "${args[@]}" --entrypoint /usr/bin/nice "$IMAGE" -n 10 "${ENTRY[@]}" \
    --upscale-check "$@" --deadline "$deadline" 2>"$log" 9>&-)
  if ! [[ "$CURRENT_ID" =~ ^[0-9a-f]{64}$ ]]; then
    echo "could not start the container" | tee -a "$log"
    timeout 30 "$DOCKER" rm -f -v "$name" >/dev/null 2>&1 9>&-
    return 125
  fi
  [ "$STOPPING" = 1 ] && kill_ours

  watchdog "$CURRENT_ID" "$name" "$label" 9>&- &
  WATCH=$!
  # The log goes to a file only, so a closed terminal cannot break it; tail shows it while it runs.
  "$DOCKER" logs -f "$CURRENT_ID" >> "$log" 2>&1 9>&- &
  FOLLOW=$!
  tail -n +1 -f --pid="$FOLLOW" "$log" 9>&- 2>/dev/null &
  TAIL=$!

  while kill -0 "$FOLLOW" 2>/dev/null; do
    wait "$FOLLOW"
    if [ "$STOPPING" = 1 ]; then
      # The container was killed; give the follower a moment to read its last lines.
      local waited=0
      while kill -0 "$FOLLOW" 2>/dev/null && [ "$waited" -lt 10 ]; do
        sleep 1
        waited=$(( waited + 1 ))
      done
      kill "$FOLLOW" 2>/dev/null
      break
    fi
  done
  wait "$FOLLOW" 2>/dev/null
  FOLLOW=""

  local code
  code=$(timeout 60 "$DOCKER" wait "$CURRENT_ID" 2>/dev/null 9>&-)
  kill "$WATCH" 2>/dev/null
  wait "$WATCH" 2>/dev/null
  WATCH=""
  kill "$TAIL" 2>/dev/null
  wait "$TAIL" 2>/dev/null
  TAIL=""
  grep '^{' "$log" > "$OUT/$label.jsonl"
  if [ -s "$OUT/watchdog.txt" ]; then
    cat "$OUT/watchdog.txt" >> "$log"
    code=137
  fi
  timeout 30 "$DOCKER" rm -f -v "$CURRENT_ID" >/dev/null 2>&1 9>&-
  CURRENT_ID=""
  [ "$STOPPING" = 1 ] && return 143
  code="${code//[^0-9]/}"
  return "${code:-1}"
}

FAILED=0
record() {
  local label="$1" code="$2" seconds="$3" note=""
  [ "$code" = 0 ] || FAILED=1
  [ "$code" = 137 ] && note=" (killed: the watchdog or the ${MEM} memory cap; see $label.log)"
  [ "$code" = 143 ] && note=" (stopped by SIG$SIGNAL)"
  echo "$(date +%H:%M:%S) $label exit $code after ${seconds}s$note" | tee -a "$STATUS"
}

for mode in "${MODES[@]}"; do
  [ "$STOPPING" = 1 ] && break
  options=(--config-dir /config --threads "$THREADS")
  pages=0
  case "$PAGE_MODES" in *" $mode "*)
    if [ "$PAGES" != "-" ]; then
      options+=(--pages /pages --max-pages "$MAX_PAGES")
      pages=1
    fi ;;
  esac
  case "$mode" in runtime | runtime-offline) options=(--config-dir /config) ;; esac
  case "$GPU_MODES" in *" $mode "*) GPU=1 ;; *) GPU=0 ;; esac
  case "$mode" in bench) options+=(--rounds 1) ;; calibrate) options+=(--rounds 2) ;; esac

  echo
  echo "== $mode"
  if ! preflight; then
    record "$mode" "skipped" 0
    continue
  fi

  started=$SECONDS
  if [ "$mode" = runtime-offline ]; then
    # The packages come down with the network, then the install runs in a container with no network at all.
    run_container "$mode-prepare" bridge 0 "$mode" "${options[@]}" --prepare
    code=$?
    record "$mode-prepare" "$code" $(( SECONDS - started ))
    if [ "$code" = 0 ] && [ "$STOPPING" = 0 ]; then
      started=$SECONDS
      run_container "$mode" none 0 "$mode" "${options[@]}"
      code=$?
      record "$mode" "$code" $(( SECONDS - started ))
    fi
    continue
  fi

  run_container "$mode" bridge "$pages" "$mode" "${options[@]}"
  code=$?
  record "$mode" "$code" $(( SECONDS - started ))
done
[ "$STOPPING" = 1 ] && echo "$(date +%H:%M:%S) stopped by SIG$SIGNAL; the modes after it did not run" | tee -a "$STATUS"

TAR="$WORK/nas-check-${RUN##*/run-}.tar.gz"
tar -czf "$TAR" -C "$RUN" results 9>&-
if [ "${KEEP_STATE:-0}" != 1 ]; then
  # Only this run's own config folder. The container wrote it as PUID 99; without root here, a container removes it.
  if ! rm -rf --one-file-system -- "$STATE" 2>/dev/null; then
    cleaner="maki-nas-check-$$-cleanup"
    NAMES+=("$cleaner")
    timeout 300 "$DOCKER" run --rm --name "$cleaner" --memory=256m --memory-swap=256m --cpus=1 --cpu-shares=256 --pids-limit=64 \
      --oom-score-adj=1000 --network none --mount "$(bind_spec "$RUN" /work)" --entrypoint /usr/bin/nice "$IMAGE" -n 10 \
      /bin/rm -rf --one-file-system /work/config >/dev/null 2>&1 9>&-
  fi
fi

echo
echo "== status"
cat "$STATUS" 2>/dev/null
echo
echo "Results: $TAR"
echo "Send that file back."
[ "$STOPPING" = 1 ] && exit 143
exit "$FAILED"
