#!/bin/bash
# Runs Maki's upscaling checks (Maki.Api --upscale-check) against an image, one container per mode, and packs every
# result into one tar.gz. It never touches a running Maki or its config: each run has its own config dir under
# <work-dir>, deleted at the end (KEEP_STATE=1 keeps it), and the pages are mounted read-only.
#
# Usage: bash nas-check.sh <image> <work-dir> [<pages> [mode ...]]
#   <image>     the image to test, such as ghcr.io/orbitmpgh/maki:<tag>
#   <work-dir>  where the config dir, the logs and the tar.gz go (about 1.5 GB free while it runs)
#   <pages>     a folder of pages or .cbz files, an image or a .cbz; "-" for the built-in sample page
#   mode        runtime runtime-offline runtime-update devices compare bench lifecycle mixed calibrate
#               (default: all of them, in that order)
# Example: bash nas-check.sh ghcr.io/orbitmpgh/maki:gpu-test /mnt/user/appdata/maki-check "/mnt/user/manga/Some Series"
#
# Safety settings (environment variables):
#   MEM=3g            container memory cap, no swap
#   MIN_FREE_MB=3072  refuses to start below MEM plus this much available host RAM; the watchdog kills a mode below it
#   MAX_MINUTES=30    the watchdog kills a mode that runs longer than this
#   CPUS=<nproc - 2>  container CPU limit; 0 leaves only the low CPU share (a limit keeps OpenVINO from pinning)
#   THREADS=8         upscale threads inside the checks
#   MAX_PAGES=6       pages taken from <pages>
#   DOCKER=docker     the docker command
set -u
cd "$(dirname "$0")" || exit 1

usage() { sed -n '6,12p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }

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

MEM="${MEM:-3g}"
MIN_FREE_MB="${MIN_FREE_MB:-3072}"
MAX_MINUTES="${MAX_MINUTES:-30}"
THREADS="${THREADS:-8}"
MAX_PAGES="${MAX_PAGES:-6}"
DOCKER="${DOCKER:-docker}"
if [ -z "${CPUS:-}" ]; then
  CPUS=$(( $(nproc) - 2 ))
  [ "$CPUS" -lt 1 ] && CPUS=1
fi

case "$MEM" in
  *g|*G) MEM_MB=$(( ${MEM%[gG]} * 1024 )) ;;
  *m|*M) MEM_MB=${MEM%[mM]} ;;
  *) echo "error: MEM must end in g or m, such as MEM=3g"; exit 2 ;;
esac
case "$MAX_MINUTES$MIN_FREE_MB$THREADS$MAX_PAGES$CPUS" in
  *[!0-9]*) echo "error: MAX_MINUTES, MIN_FREE_MB, THREADS, MAX_PAGES and CPUS must be whole numbers"; exit 2 ;;
esac

if [ "$PAGES" != "-" ] && [ ! -e "$PAGES" ]; then
  echo "error: $PAGES does not exist"; exit 1
fi

mkdir -p "$WORK" || exit 1
WORK="$(cd "$WORK" && pwd)"
STAMP="$(date +%Y%m%d-%H%M%S)"
STATE="$WORK/state"
OUT="$WORK/out/$STAMP"
STATUS="$OUT/status.txt"

# Only one run at a time: two would share the config dir and the host's memory.
exec 9> "$WORK/.nas-check.lock"
if ! flock -n 9; then
  echo "error: another nas-check.sh is running in $WORK"; exit 1
fi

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

preflight || exit 1
if ! "$DOCKER" image inspect "$IMAGE" >/dev/null 2>&1; then
  "$DOCKER" pull "$IMAGE" || exit 1
  preflight || exit 1
fi

# nice wraps the image's own entrypoint, so its PUID and render-group handling still runs.
mapfile -t ENTRY < <("$DOCKER" image inspect -f '{{range .Config.Entrypoint}}{{println .}}{{end}}' "$IMAGE" | sed '/^$/d')
[ "${#ENTRY[@]}" -gt 0 ] || ENTRY=(/entrypoint.sh)

mkdir -p "$STATE" "$OUT" || exit 1
{
  echo "image: $IMAGE ($("$DOCKER" image inspect -f '{{.Id}}' "$IMAGE" 2>/dev/null))"
  echo "pages: $PAGES"
  echo "modes: ${MODES[*]}"
  echo "MEM=$MEM MIN_FREE_MB=$MIN_FREE_MB MAX_MINUTES=$MAX_MINUTES CPUS=$CPUS THREADS=$THREADS MAX_PAGES=$MAX_PAGES"
  echo "host: $(uname -r), $(nproc) CPUs"
  ls -l /dev/dri 2>&1
} > "$OUT/run.txt"

NAME=""
WATCH=""
cleanup() {
  [ -n "$WATCH" ] && kill "$WATCH" 2>/dev/null
  [ -n "$NAME" ] && "$DOCKER" rm -f "$NAME" >/dev/null 2>&1
}
trap cleanup EXIT
trap 'echo; echo "stopping"; exit 130' INT TERM

# One container for one mode (or one phase of it), with its own watchdog window. Returns the container's exit code.
run_container() {
  local label="$1" network="$2"
  shift 2
  local log="$OUT/$label.log"
  local args=(--name "$NAME" --memory="$MEM" --memory-swap="$MEM" --oom-score-adj=1000 --cpu-shares=256 --pids-limit=1024
    -e PUID=99 -e PGID=100 -v "$STATE:/config")
  [ "$CPUS" -gt 0 ] && args+=(--cpus="$CPUS")
  [ "$network" = none ] && args+=(--network none)
  [ "$PAGES" != "-" ] && args+=(-v "$PAGES:/pages:ro")
  if [ "${GPU:-0}" = 1 ] && [ -e /dev/dri ]; then
    args+=(--device /dev/dri)
  fi

  "$DOCKER" rm -f "$NAME" >/dev/null 2>&1
  rm -f "$OUT/watchdog.txt"
  if ! "$DOCKER" run -d "${args[@]}" --entrypoint /usr/bin/nice "$IMAGE" -n 10 "${ENTRY[@]}" --upscale-check "$@" >/dev/null; then
    echo "could not start the container" | tee "$log"
    return 125
  fi

  local pid
  pid=$("$DOCKER" inspect -f '{{.State.Pid}}' "$NAME" 2>/dev/null)

  # The watchdog kills the process directly rather than through Docker, which may stall when memory is short, and reads
  # /proc with builtins only. It closes the lock's descriptor, so a watchdog left behind cannot hold the lock. Where the
  # container's PID is not in this host's process list (Docker Desktop), it falls back to docker kill.
  (
    renice -n -5 -p $BASHPID >/dev/null 2>&1
    start=$SECONDS
    direct=0
    kill -0 "$pid" 2>/dev/null && direct=1
    while true; do
      if [ "$direct" = 1 ]; then
        kill -0 "$pid" 2>/dev/null || break
      else
        [ "$("$DOCKER" inspect -f '{{.State.Running}}' "$NAME" 2>/dev/null)" = true ] || break
      fi
      a=$(avail_mb)
      reason=""
      if [ "$a" -lt "$MIN_FREE_MB" ]; then
        reason="host RAM available fell to ${a} MB (limit ${MIN_FREE_MB} MB)"
      elif [ $(( SECONDS - start )) -ge $(( MAX_MINUTES * 60 )) ] && [ $(( SECONDS - start )) -gt 0 ]; then
        reason="ran longer than ${MAX_MINUTES} minutes"
      fi
      if [ -n "$reason" ]; then
        if [ "$direct" = 1 ]; then kill -9 "$pid" 2>/dev/null; else "$DOCKER" kill "$NAME" >/dev/null 2>&1; fi
        echo "WATCHDOG: killed $label: $reason" | tee "$OUT/watchdog.txt" >&2
        break
      fi
      sleep 1
    done
  ) 9>&- &
  WATCH=$!

  "$DOCKER" logs -f "$NAME" 2>&1 9>&- | tee "$log"
  local code
  code=$("$DOCKER" wait "$NAME" 2>/dev/null || echo 1)
  kill "$WATCH" 2>/dev/null
  wait "$WATCH" 2>/dev/null
  WATCH=""
  grep '^{' "$log" > "$OUT/$label.jsonl"
  if [ -s "$OUT/watchdog.txt" ]; then
    cat "$OUT/watchdog.txt" >> "$OUT/$label.log"
    code=137
  fi
  "$DOCKER" rm -f "$NAME" >/dev/null 2>&1
  code="${code//[^0-9]/}"
  return "${code:-1}"
}

FAILED=0
record() {
  local label="$1" code="$2" seconds="$3" note=""
  [ "$code" = 0 ] || FAILED=1
  [ "$code" = 137 ] && note=" (killed: the watchdog or the ${MEM} memory cap; see $label.log)"
  echo "$(date +%H:%M:%S) $label exit $code after ${seconds}s$note" | tee -a "$STATUS"
}

for mode in "${MODES[@]}"; do
  NAME="maki-upscale-check-$$-$mode"
  options=(--config-dir /config --threads "$THREADS")
  case "$PAGE_MODES" in *" $mode "*) [ "$PAGES" != "-" ] && options+=(--pages /pages --max-pages "$MAX_PAGES") ;; esac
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
    run_container "$mode-prepare" bridge "$mode" "${options[@]}" --prepare
    code=$?
    record "$mode-prepare" "$code" $(( SECONDS - started ))
    if [ "$code" = 0 ]; then
      started=$SECONDS
      run_container "$mode" none "$mode" "${options[@]}"
      code=$?
      record "$mode" "$code" $(( SECONDS - started ))
    fi
    continue
  fi

  run_container "$mode" bridge "$mode" "${options[@]}"
  code=$?
  record "$mode" "$code" $(( SECONDS - started ))
done
NAME=""

TAR="$WORK/nas-check-$STAMP.tar.gz"
tar -czf "$TAR" -C "$WORK/out" "$STAMP" 9>&-
if [ "${KEEP_STATE:-0}" != 1 ]; then
  # The container wrote the config dir as PUID 99; without root here, a container removes it.
  rm -rf "$STATE" 2>/dev/null || "$DOCKER" run --rm -v "$WORK:/work" --entrypoint /bin/rm "$IMAGE" -rf /work/state >/dev/null 2>&1
fi

echo
echo "== status"
cat "$STATUS"
echo
echo "Results: $TAR"
echo "Send that file back."
exit "$FAILED"
