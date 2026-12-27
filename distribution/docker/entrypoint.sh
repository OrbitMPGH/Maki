#!/bin/bash
set -e

PUID=${PUID:-1000}
PGID=${PGID:-1000}

# Started as another user already (docker run --user, a read-only root setup, Kubernetes runAsUser):
# there is no ownership to fix and no user to switch to, so PUID and PGID do nothing.
as_root=1
[ "$(id -u)" = "0" ] || as_root=0

# linuxserver-style user mapping: run with the host user's uid/gid so files in
# /config and the library get the right owner. gosu takes numeric ids directly,
# so no passwd/group entries are needed (the base image may already use these ids).
if [ "$as_root" -eq 1 ]; then
  mkdir -p /config
elif [ "${MAKI_CONFIG_DIR:-/config}" = "/config" ] && ! [ -w /config ]; then
  echo "Error: /config is missing or not writable by user $(id -u):$(id -g). Give that user the folder on the host, or drop the --user option and set PUID and PGID instead." >&2
  exit 1
fi
# Only touch what is not already ours: /config holds the page caches and the multi-GB dump, and a
# recursive chown over that on every start can take minutes on spinning disks.
if [ "$as_root" -eq 1 ]; then
  find /config \( ! -user "$PUID" -o ! -group "$PGID" \) -exec chown -h "$PUID:$PGID" {} +
fi

export HOME=/config

# With a read-only root and no tmpfs, /tmp takes no files, and large uploads, archive unpacking and the
# browser all need some.
if [ -z "${TMPDIR:-}" ] && ! [ -w /tmp ]; then
  export TMPDIR="${MAKI_CONFIG_DIR:-/config}/cache/tmp"
  mkdir -p "$TMPDIR"
  [ "$as_root" -eq 0 ] || chown "$PUID:$PGID" "${TMPDIR%/tmp}" "$TMPDIR"
fi

# A crash in native code would otherwise leave a core file as big as Maki's memory in the container.
ulimit -c 0

# Preload jemalloc for Maki (dotnet and its .NET child processes) on x86_64, leaving entrypoint
# helpers, HEALTHCHECK and Chromium on their own allocators. arm64 defaults to glibc until measured
# on 4 KiB kernels (opt in with MAKI_ALLOCATOR=jemalloc). Set MAKI_ALLOCATOR=glibc to opt out on
# x86_64, or MALLOC_CONF to override jemalloc tuning. Operator-supplied LD_PRELOAD entries keep
# priority ahead of jemalloc.
alloc_env=()

# LD_PRELOAD split once on colons, spaces and tabs, as ld.so reads it.
preload_has_jemalloc=0
preload_without_jemalloc=""
for token in $(printf '%s' "${LD_PRELOAD:-}" | tr ':\t' '  '); do
  case "$(basename -- "$token")" in
    libjemalloc.so|libjemalloc.so.*) preload_has_jemalloc=1 ;;
    *) preload_without_jemalloc="${preload_without_jemalloc:+${preload_without_jemalloc}:}$token" ;;
  esac
done

configure_glibc_fallback() {
  if [ "$preload_has_jemalloc" -eq 1 ]; then
    alloc_env+=("LD_PRELOAD=$preload_without_jemalloc")
    if [ -n "${MALLOC_CONF:-}" ]; then
      alloc_env+=("MALLOC_CONF=")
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
      if [ "$preload_has_jemalloc" -eq 0 ]; then
        preload="${preload:+${preload}:}${jemalloc_lib}"
      fi
      alloc_env+=(
        "LD_PRELOAD=$preload"
        "MALLOC_CONF=${MALLOC_CONF:-narenas:2,dirty_decay_ms:50,muzzy_decay_ms:0,tcache_max:1024}"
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

if [ "$as_root" -eq 0 ]; then
  exec env "${alloc_env[@]}" dotnet /app/Maki.Api.dll "$@"
fi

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
