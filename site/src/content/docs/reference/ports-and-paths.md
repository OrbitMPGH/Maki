---
title: Ports, paths and files on disk
description: The port Maki listens on, what is in the config folder, where trash goes, and which URLs Maki serves.
---

Paths below are relative to the config folder, which is set by `MAKI_CONFIG_DIR` and is `/config` in the container.

## Port

Maki listens on `8990`. The port is the `port` value in `config.json`, read at startup.

If you change it, update the container side of the `ports` mapping in your compose file too. The health check reads `port` from `config.json`, so it follows.

## The config folder

The config folder is `/config` in the container. The Windows app uses `%LOCALAPPDATA%\Maki`, and a server started by hand falls back to `%APPDATA%\Maki`. The Linux service in the tarball uses `/var/lib/maki`, and a server started by hand on Linux uses `~/.config/Maki`. The full order is in [Environment variables](/Maki/reference/environment-variables/). Maki creates most of these on first start.

| Path | What it holds |
|---|---|
| `config.json` | Written on first start. Port, bind address, log level, HTTP request logging, access log, slow-request threshold, log file size and count. No credentials. |
| `maki.db` | The main SQLite database: the library, accounts and settings. |
| `maki.lock` | Held while Maki runs, so a second Maki cannot use the same folder. One that starts while another is stopping waits up to 45 seconds, then gives up and says so in the log. |
| `mangabaka.db` | The local MangaBaka metadata database. Maki downloads it in the background. |
| `embeddings.db` | The embeddings database used by semantic search. |
| `reco-edges.db`, `coread-edges.db`, `taste-vectors.db`, `reader-cohorts.db` | Precomputed recommendation data. Optional: a missing file leaves its signal empty. |
| `models/` | Downloaded embedding model files, and `model.mapped.onnx` with its data and stamp files (about 110 MB), a memory-mapped copy written on the first search by meaning. |
| `gpu-runtime/` | Intel's GPU runtime for server upscaling, about 430 MB, once one is downloaded, and `offline/` for packages you supply (see [Environment variables](/Maki/reference/environment-variables/#server-upscaling)). Backups never include it. |
| `logs/` | Rolling log files. `config.json` sets the size cap per file (20 MB) and files kept (7). |
| `cache/` | Downloads, reader thumbnails, source and conversion previews. Regenerated as needed and cleaned automatically. |
| `MediaCover/` | Cover images for the library. |
| `backups/` | Backup archives made from **Settings → System → Backup & restore**. |
| `restore-pending/` | A restore staged for the next startup. Normally empty. |
| `dataprotection-keys/` | Keys that sign session cookies and antiforgery tokens. Anyone holding them can sign in as any user. Backups never include this folder. Keep it private. |

## The library mount

Maki has no fixed library path. The examples mount a host folder as `/path/to/manga-library:/library`. Add `/library` as a root folder during setup or under **Settings → Library → Root folders**.

## `.maki-trash`

Maki moves removed files into a `.maki-trash` folder inside the root folder they came from, so trash counts against that volume's space.

| Path | What it holds |
|---|---|
| `<root>/.maki-trash/bin/<series id>/` | Files you deleted. They can be restored from the recycle bin. |
| `<root>/.maki-trash/<series id>/` | Files replaced by an upgrade. |
| `<root>/.maki-trash/<series id>/conv-*` | Originals replaced by page conversion. |

Retention is set in Settings and defaults to 14 days for both kinds. `0` purges on the next housekeeping run.

## URLs

| Path | What it is |
|---|---|
| `/` | The web app. |
| `/api/v1` | The REST API. See [API keys and the OpenAPI spec](/Maki/reference/api/). |
| `/api/v1/opds/{token}` | OPDS feed for reading apps. Token from **Settings → Reading → Reading apps (OPDS)**. |
| `/komga` | Komga-compatible API. Komga-only apps use `http://host:8990/komga` as their address. |
| `/signalr/events` | Live-update connection for the web app. |
| `/initialize.json` | Startup info for the web app. The health check requests it. |
| `/swagger` | Swagger UI. Development environment only. |
