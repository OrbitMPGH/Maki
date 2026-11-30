# Upscaling checks on the NAS

`nas-check.sh` runs `Maki.Api --upscale-check` against an image, one container per mode, and leaves one `tar.gz` of the results. It uses its own config dir under the work folder (deleted at the end), mounts the pages read-only, and never touches the running Maki or its config.

On the Unraid console, as root:

```
bash nas-check.sh ghcr.io/orbitmpgh/maki:<tag> /mnt/user/appdata/maki-check "/mnt/user/<library>/<Series>"
```

The last line it prints is the path of the `tar.gz` to send back. Add mode names after the pages to run only those (`devices compare`, for example).

Each container gets 3 GB of memory with no swap, a CPU limit, `nice`, the lowest OOM priority and `/dev/dri` only for the GPU modes. The script refuses to start with less than `MEM` plus 3 GB of available RAM, and a watchdog kills a mode that runs past 30 minutes or when available RAM falls under 3 GB. A mode that fails or is killed is written to `status.txt` and the next one runs. The header of the script lists the settings (`MEM`, `MIN_FREE_MB`, `MAX_MINUTES`, `CPUS`, `THREADS`, `MAX_PAGES`).

It needs about 1.5 GB free in the work folder while it runs: Intel's GPU runtime is downloaded into the config dir and unpacked there, and `runtime-offline` and `runtime-update` make copies of it.
