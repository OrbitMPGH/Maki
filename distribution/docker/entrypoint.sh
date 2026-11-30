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
  exec setpriv --reuid "$PUID" --regid "$PGID" --groups "$PGID$extra" dotnet /app/Maki.Api.dll "$@"
fi
exec gosu "$PUID:$PGID" dotnet /app/Maki.Api.dll "$@"
