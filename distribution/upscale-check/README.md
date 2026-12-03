# Upscaling checks on the NAS

`nas-check.sh` runs `Maki.Api --upscale-check` against an image, one container per mode, and leaves one `tar.gz` of the results. Each run makes its own folder under the work folder (`run-<time>-<random>`), binds only its `config/` to the container's `/config` and deletes that at the end, mounts the pages read-only for the modes that read them, and never touches the running Maki or its config.

On the Unraid console, as root, inside `tmux`, `screen` or `nohup` so a closed terminal does not end it halfway:

```
tmux new -s maki-check
bash nas-check.sh ghcr.io/orbitmpgh/maki:<tag> /mnt/user/appdata/maki-check "/mnt/user/<library>/<Series>"
```

The last line it prints is the path of the `tar.gz` to send back. Add mode names after the pages to run only those (`devices compare`, for example).

The work folder must be new, empty, or one the script made before (it leaves a `.maki-nas-check` file there); anything else is refused. Only one run goes at a time on the host, whatever its work folder. Ctrl-C, `kill` or a closed terminal stops the running container within seconds, writes what ran to `status.txt` and still packs the `tar.gz`.

Each container gets 3 GB of memory with no swap, a CPU limit, `nice`, the lowest OOM priority and `/dev/dri` only for the GPU modes. The script refuses to start with less than `MEM` plus 3 GB of available RAM, and a watchdog kills a mode that runs past 30 minutes or when available RAM falls under 3 GB; each check stops itself a little before that and prints its summary. A mode that fails or is killed is written to `status.txt` and the next one runs. The header of the script lists the settings (`MEM`, `MIN_FREE_MB`, `MAX_MINUTES`, `CPUS`, `THREADS`, `MAX_PAGES`) and their ranges; a value outside them is refused before anything starts.

It needs about 1.5 GB free in the work folder while it runs: Intel's GPU runtime is downloaded into the run's config folder and unpacked there, and `runtime-offline` and `runtime-update` make copies of it.
