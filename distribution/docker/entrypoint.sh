#!/bin/bash
set -e

PUID=${PUID:-1000}
PGID=${PGID:-1000}

# linuxserver-style user mapping: run with the host user's uid/gid so files in
# /config and the library get the right owner. gosu takes numeric ids directly,
# so no passwd/group entries are needed (the base image may already use these ids).
mkdir -p /config
# Only touch what is not already ours: /config holds the page caches and the multi-GB dump, and a
# recursive chown over that on every start can take minutes on spinning disks.
find /config \( ! -user "$PUID" -o ! -group "$PGID" \) -exec chown -h "$PUID:$PGID" {} +

export HOME=/config

# Preload jemalloc for Maki (dotnet and its .NET child processes) on x86_64, leaving entrypoint
# helpers, HEALTHCHECK and Chromium on their own allocators. arm64 defaults to glibc until measured
# on 4 KiB kernels (opt in with MAKI_ALLOCATOR=jemalloc). Set MAKI_ALLOCATOR=glibc to opt out on
# x86_64, or MALLOC_CONF to override jemalloc tuning. Operator-supplied LD_PRELOAD entries keep
# priority ahead of jemalloc.
alloc_env=()
is_jemalloc_token() {
  local base
  base=$(basename -- "$1")
  case "$base" in
    libjemalloc.so|libjemalloc.so.*) return 0 ;;
    *) return 1 ;;
  esac
}

configure_glibc_fallback() {
  if [ -n "${LD_PRELOAD:-}" ]; then
    local normalized remaining=() stripped=0 token
    normalized=$(printf '%s' "$LD_PRELOAD" | tr ':\t' '  ')
    for token in $normalized; do
      if is_jemalloc_token "$token"; then
        stripped=1
      else
        remaining+=("$token")
      fi
    done
    if [ "$stripped" -eq 1 ]; then
      local joined=""
      if [ "${#remaining[@]}" -gt 0 ]; then
        joined=$(IFS=:; printf '%s' "${remaining[*]}")
      fi
      alloc_env+=("LD_PRELOAD=$joined")
      if [ -n "${MALLOC_CONF:-}" ]; then
        alloc_env+=("MALLOC_CONF=")
      fi
    fi
  fi
  alloc_env+=(
    "MALLOC_ARENA_MAX=${MALLOC_ARENA_MAX:-2}"
    "MALLOC_MMAP_THRESHOLD_=${MALLOC_MMAP_THRESHOLD_:-131072}"
    "MALLOC_TRIM_THRESHOLD_=${MALLOC_TRIM_THRESHOLD_:-131072}"
  )
}

if [ -z "${MAKI_ALLOCATOR:-}" ]; then
  case "$(uname -m)" in
    x86_64) allocator="jemalloc" ;;
    *) allocator="glibc" ;;
  esac
else
  allocator="$MAKI_ALLOCATOR"
fi

case "${allocator,,}" in
  jemalloc)
    jemalloc_lib=""
    for candidate in /usr/lib/*-linux-gnu/libjemalloc.so.2; do
      if [ -f "$candidate" ]; then
        jemalloc_lib="$candidate"
        break
      fi
    done
    if [ -n "$jemalloc_lib" ]; then
      preload="${LD_PRELOAD:-}"
      has_jemalloc=0
      if [ -n "$preload" ]; then
        normalized=$(printf '%s' "$preload" | tr ':\t' '  ')
        for token in $normalized; do
          if is_jemalloc_token "$token"; then
            has_jemalloc=1
            break
          fi
        done
      fi
      if [ "$has_jemalloc" -eq 0 ]; then
        preload="${preload:+${preload}:}${jemalloc_lib}"
      fi
      alloc_env+=(
        "LD_PRELOAD=$preload"
        "MALLOC_CONF=${MALLOC_CONF:-narenas:4,dirty_decay_ms:50,muzzy_decay_ms:0,tcache_max:4096}"
      )
    else
      echo "Warning: libjemalloc.so.2 not found; falling back to glibc allocator" >&2
      configure_glibc_fallback
    fi
    ;;
  glibc)
    configure_glibc_fallback
    ;;
  *)
    echo "Warning: unknown MAKI_ALLOCATOR='$allocator'; falling back to glibc allocator" >&2
    configure_glibc_fallback
    ;;
esac

# The upscaler's GPU engine opens /dev/dri/renderD*. Those nodes belong to a host group whose number
# differs per machine, so the app joins whichever groups own them. A node owned by group 0 is left as
# it is, since no unprivileged user can open it. Never chmod a device node from here.
extra=""
for node in /dev/dri/renderD*; do
  [ -c "$node" ] || continue
  gid=$(stat -L -c '%g' "$node" 2>/dev/null) || continue
  [ "$gid" = "0" ] && continue
  case ",$PGID$extra," in *",$gid,"*) ;; *) extra="$extra,$gid" ;; esac
done

if [ -n "$extra" ]; then
  # gosu sets HOME to the user's home in /etc/passwd, or / without an entry; setpriv keeps ours.
  home=$(getent passwd "$PUID" | cut -d: -f6)
  export HOME="${home:-/}"
  exec setpriv --reuid "$PUID" --regid "$PGID" --groups "$PGID$extra" env "${alloc_env[@]}" dotnet /app/Maki.Api.dll "$@"
fi
exec gosu "$PUID:$PGID" env "${alloc_env[@]}" dotnet /app/Maki.Api.dll "$@"
