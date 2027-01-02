---
title: Backup and restore
description: Snapshots, migrations and restoring.
---

**Settings → System → Backup** takes zip snapshots of the database plus `config.json`,
which together are everything that cannot be cheaply regenerated. The MangaBaka dump, embeddings,
covers and cache are excluded so backups stay small. Backups live in `{ConfigDir}/backups`. By
default Maki keeps the newest 5 of each kind (automatic, manual and scheduled), and **Backups to
keep** under **Schedule** changes that.

![The Backup & restore card with the latest automatic backup, Restore and All backups, Back up now, Restore from file, the Back up on a schedule switch and Backups to keep](../../../../assets/ui/settings/backup.webp)

Maki also backs up automatically **before any upgrade applies a database migration**. Migrations are
forward-only, so this is your recovery path if an upgrade goes wrong.

:::caution
Backups hold API keys and passwords in plain text: the keys, tokens and passwords Maki uses to reach
other services, such as indexers, the download client, Kitsu and MangaUpdates, and notification
connections. Only the passwords you sign in to Maki with and Maki's own API keys are stored as
hashes. Treat a downloaded backup like a password.
:::

**Restoring** replaces the database and settings, then restarts Maki. Comics are not part of a
backup. A chapter file you deleted after the backup was made shows as missing until you download it
again. If the recycle bin still has the file, it stays in `.maki-trash/bin` in the library folder for as
long as the recycle bin keeps files, and at least 7 days, and you can move it back by hand.

- Under Docker (`restart: unless-stopped`) or systemd, it comes back on its own.
- The Windows app restarts Maki too. A bare `dotnet run`, or a tarball started by hand instead of
  through systemd, stays down until you start it again.
- You can restore a backup from another machine, but not one from a newer Maki version or one older
  than this build's oldest migration.
