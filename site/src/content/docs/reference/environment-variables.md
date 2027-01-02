---
title: Environment variables
description: Every MAKI_* variable Maki reads, plus PUID and PGID from the container, with defaults.
---

Most installs need none of these. Set them in the compose file's `environment` list or with `docker run -e`, then restart Maki. For the Linux service, add an `Environment=NAME=value` line to the `[Service]` section of `maki.service`, then run `systemctl daemon-reload` and restart the service.

In the timer and cache variables below, a value that is not a whole number or is negative falls back to the default.

## Container

| Variable | Default | What it does |
|---|---|---|
| `PUID` | `1000` | User ID Maki runs as. On each start the container changes the owner of anything in `/config` that is not already `PUID:PGID`. Does nothing when the container is started with `--user` or `runAsUser`. |
| `PGID` | `1000` | Group ID Maki runs as. Does nothing with `--user` or `runAsUser` either. |
| `MAKI_RUNTIME` | `docker` in the image | `docker` or `desktop`. Any other value is treated as unset. Unset: Docker if `/.dockerenv` exists, otherwise a bare start. The update check reports Docker as `IsDocker`. |
| `MAKI_CONFIG_DIR` | `/config` in the image | Folder for the database, logs, covers, caches and `config.json`. Can start with `~/`. Unset: `/config` if it exists, otherwise `%APPDATA%\Maki` on Windows. The Windows app sets it to `%LOCALAPPDATA%\Maki`. See [Ports, paths and files on disk](/Maki/reference/ports-and-paths/). |
| `MAKI_ALLOCATOR` | `jemalloc` on x86_64, `glibc` on arm64 | Docker image only. The native memory allocator for Maki and its .NET helper processes. The headless browser keeps the system one. `glibc` goes back to the system allocator used before 0.40.0, and `jemalloc` turns jemalloc on for arm64. Any other value falls back to `glibc` with a warning in the log. `MALLOC_CONF` overrides jemalloc's tuning. |
| `MAKI_DESKTOP_UPDATE_FEED` | GitHub releases | Folder or URL holding `vpk pack` output, read by the Windows app instead of GitHub releases. Use it to test an update before it is published. |

`MAKI_DESKTOP_SERVER`, `MAKI_DESKTOP_PARENT`, `MAKI_SHARED_DUMP_DIR`, `MAKI_REQUIRE_7ZIP` and `MAKI_REQUIRE_OPENVINO` are for development, CI and internal use, so they are not listed here.

## Sign-in

| Variable | Default | What it does |
|---|---|---|
| `MAKI_ALLOW_LOCAL_LOGIN` | Off | `1` or `true` allows password sign-in for everyone when `auth.oidconly` is on. Admins can always use a password. For when the identity provider is down. |

## Startup and memory

| Variable | Default | What it does |
|---|---|---|
| `MAKI_STARTUP_SEQUENCE` | On | The startup jobs run one after another as soon as the one before finishes, so a restart has its first source sync within a couple of minutes. `0` starts each at its own fixed time instead, up to 30 minutes after boot. |
| `MAKI_DUMP_BOOT_DOWNLOAD` | On | With no MangaBaka database installed, the download starts about 5 seconds after boot. `0` delays it to 2 minutes. |
| `MAKI_DROP_SCAN_CACHE` | On | After a scan reads a file end to end, the OS drops its cached pages. Linux only. `0` keeps them, which suits a machine with RAM to spare. |
| `MAKI_EMBED_IDLE_MINUTES` | `1` | Minutes idle before the embedding model is unloaded from memory. `0` keeps it loaded. |
| `MAKI_ARTIFACT_IDLE_MINUTES` | `1` | Minutes idle before the in-memory catalogue and recommendation indexes are dropped. `0` keeps them loaded. |
| `MAKI_VECTOR_IDLE_MINUTES` | `1` | Minutes idle before the search vectors are dropped from memory. `0` keeps them loaded. |
| `MAKI_SNAPSHOT_MMAP` | On | The search vectors, catalogue indexes and co-read graph are read in place from their snapshot files instead of being copied into memory, so the OS can drop those pages under pressure. `0` copies them into memory instead, for a filesystem where memory-mapped files misbehave. |
| `MAKI_EMBED_MMAP` | On | The search model's weights are read from a memory-mapped copy of the model (about 110 MB in the config folder, written on the first search by meaning) instead of being copied into memory, which saves about 100 MB while the model is loaded. Applies to the CPU provider. `0` turns it off, for a filesystem where memory-mapped files misbehave. |
| `MAKI_BROWSER_IDLE_MINUTES` | `1` | Minutes idle before the headless browser used by some sources shuts down. `0` keeps it running. |
| `MAKI_CORE_IDLE_MINUTES` | `2` | Minutes with no requests and no background work before Maki closes idle database connections and hands freed memory back to the OS. Never shorter than `MAKI_ARTIFACT_IDLE_MINUTES`. `0` turns it off, and so does `0` for `MAKI_ARTIFACT_IDLE_MINUTES`. |
| `MAKI_POST_STARTUP_TRIM` | On | Linux only. Once the server is up and has been quiet for a few seconds, Maki hands the memory startup used back to the OS once. `0` skips it. It is also skipped when `MAKI_CORE_IDLE_MINUTES` or `MAKI_ARTIFACT_IDLE_MINUTES` is `0`. |
| `MAKI_EF_QUERY_CACHE_MINUTES` | `20` | Minutes a compiled database query is kept after its last use. A dropped query takes a few milliseconds to compile again. `0` keeps every query for as long as Maki runs. |

## Archive imports

| Variable | Default | What it does |
|---|---|---|
| `MAKI_NATIVE_REPACK` | On | Large `.7z`, `.cb7`, `.rar` and `.cbr` archives are unpacked by the 7-Zip that ships with Maki, in a separate process. `0` or `false` unpacks them inside Maki instead, which is slower and holds more memory. |
| `MAKI_7ZIP_PATH` | The bundled 7-Zip | Path to a 7-Zip executable to use instead of the bundled one. It must be 7-Zip 26.06 or newer. Maki never runs a 7-Zip it finds on the `PATH`. |

## Server upscaling

| Variable | Default | What it does |
|---|---|---|
| `MAKI_UPSCALE_ENGINE` | Unset | `onnxruntime` never loads OpenVINO, on the CPU or the GPU, so it also keeps server upscaling off an Intel GPU. `openvino` runs Maki 2x on OpenVINO's CPU engine once a test run in a separate process has passed, and on ONNX Runtime otherwise. Unset, Maki measures both on this machine the first time upscaling runs and keeps the faster one, with ONNX Runtime unless OpenVINO is at least 5% faster. Wins over the engine setting. |
| `MAKI_UPSCALE_GPU` | Unset | `0` never looks for or uses an Intel GPU and never downloads Intel's GPU runtime. |
| `MAKI_GPU_RUNTIME_DIR` | Unset | A folder that already holds Intel's GPU runtime: `lib/libigdrcl.so` and the libraries beside it. Maki uses it as it is, never writes to it, and downloads nothing. For servers without internet access and for config volumes mounted `noexec`, which cannot load libraries. |

The GPU engine needs Intel's OpenCL runtime, which is not in the image. Maki downloads the latest release from Intel's GitHub releases, about 112 MB: `intel/compute-runtime` and the `intel/intel-graphics-compiler` release it names. It checks every file against the SHA-256 Intel publishes with the release and unpacks it into `gpu-runtime/intel/<version>/` in the config folder, about 430 MB. A host or derived image with Intel's `intel-opencl-icd` installed needs no download.

For a server without internet access, put these four packages in `gpu-runtime/offline/` in the config folder:

- `intel-opencl-icd_<version>_amd64.deb` and `libigdgmm12_<version>_amd64.deb` from the compute-runtime release
- `intel-igc-core-2_<version>_amd64.deb` and `intel-igc-opencl-2_<version>_amd64.deb` from the graphics compiler release

Beside them, add a `SHA256SUMS` file with one line per package in `sha256sum` format. The compute-runtime release's `ww*.sum` file and the checksum list on the graphics compiler release page have these lines. When Maki can reach GitHub, it checks the packages against Intel's lists instead, and uses them only when they are the latest release. When it cannot, it checks them against `SHA256SUMS` and uses them unless the last release it saw on GitHub is newer.

## Embeddings

| Variable | Default | What it does |
|---|---|---|
| `MAKI_EMBED_PROVIDER` | `cpu` | `cuda` runs the embedding model on an NVIDIA GPU. Any other value runs it on the CPU. |
| `MAKI_EMBED_PRECISION` | `int8` on CPU, `fp32` on CUDA | Model precision: `int8` (or `quantized`) or `fp32` (or `float32`). |
| `MAKI_EMBED_BATCH` | `32` on CPU, `128` on CUDA | Items per batch when computing embeddings. |
| `MAKI_EMBED_MODEL_URL` | The Snowflake Arctic Embed M model on Hugging Face, for the chosen precision | URL the model file is downloaded from. |
| `MAKI_EMBED_VOCAB_URL` | The `vocab.txt` of the same model on Hugging Face | URL the tokenizer vocabulary is downloaded from. |
| `MAKI_RERANKER_ENABLED` | On | `0` switches off the second model, which sorts the closest Smart search matches once more. It is not downloaded then. |
| `MAKI_RERANKER_MODEL_URL` | The Jina Reranker v1 Turbo model on Hugging Face, about 38 MB | URL that model is downloaded from. |
| `MAKI_RERANKER_VOCAB_URL` | The `vocab.json` of the same model on Hugging Face | URL its vocabulary is downloaded from. |
| `MAKI_RERANKER_MERGES_URL` | The `merges.txt` of the same model on Hugging Face | URL its merge rules are downloaded from. |

## Source domains

Each variable overrides the built-in domain or API host of one source. To find a working mirror and set one, see [Mirror overrides](/Maki/guides/sources/mirror-overrides/).

| Variable | Default | What it does |
|---|---|---|
| `MAKI_SOURCE_TCBSCANS_BASEURL` | Built-in domain | Domain for TCB Scans. |
| `MAKI_SOURCE_RAWKUMA_BASEURL` | Built-in domain | Domain for Rawkuma. |
| `MAKI_SOURCE_MANHWAWEB_APIURL` | Built-in API host | API host for ManhwaWeb. |
| `MAKI_SOURCE_ANIMESAMA_BASEURL` | Built-in domain | Domain for Anime-Sama. |
| `MAKI_SOURCE_SHINIGAMI_APIURL` | Built-in API host | API host for Shinigami. |
| `MAKI_SOURCE_SHINIGAMI_BASEURL` | Built-in domain | Site domain for Shinigami. |
| `MAKI_SOURCE_MANHUAGUI_BASEURL` | Built-in domain | Domain for Manhuagui. |
| `MAKI_SOURCE_OLYMPUS_BASEURL` | Built-in domain | Domain for Olympus Scanlation. |
| `MAKI_SOURCE_CUUTRUYEN_BASEURL` | Built-in domain | Domain for Cứu Truyện. |
| `MAKI_SOURCE_TEAMX_BASEURL` | Built-in domain | Domain for Team-X. |
| `MAKI_SOURCE_MANGAWORLD_BASEURL` | Built-in domain | Domain for MangaWorld. |
| `MAKI_SOURCE_MANGALIB_APIURL` | Built-in API host | API host for MangaLib. |

## Tracker endpoints

These point a tracker at a different API or OAuth address. They exist so end-to-end tests can use mocks. Leave them unset.

| Variable | Default | What it does |
|---|---|---|
| `MAKI_SCROBBLE_ANILIST_API` | `https://graphql.anilist.co` | AniList GraphQL endpoint. |
| `MAKI_SCROBBLE_ANILIST_OAUTH` | `https://anilist.co/api/v2/oauth` | AniList OAuth endpoint. |
| `MAKI_SCROBBLE_MAL_API` | `https://api.myanimelist.net/v2` | MyAnimeList API. |
| `MAKI_SCROBBLE_MAL_OAUTH` | `https://myanimelist.net/v1/oauth2` | MyAnimeList OAuth endpoint. |
| `MAKI_SCROBBLE_KITSU_API` | `https://kitsu.app/api/edge` | Kitsu API. |
| `MAKI_SCROBBLE_KITSU_OAUTH` | `https://kitsu.app/api/oauth` | Kitsu OAuth endpoint. |
| `MAKI_SCROBBLE_MANGABAKA_API` | `https://api.mangabaka.org` | MangaBaka API. |
| `MAKI_SCROBBLE_MANGAUPDATES_API` | `https://api.mangaupdates.com/v1` | MangaUpdates API. |
