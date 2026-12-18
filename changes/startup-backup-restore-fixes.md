---
type: fix
section: Settings
---
Fixed startup, backup and restore problems that could stop an instance or leave files behind:

- An interrupted Health delete or repair no longer stops Maki from starting when its library folder is offline or its files changed since. The repair waits for the folder, or shows on the Health page as failed.
- Restoring a backup keeps this machine's port and network setting, so a desktop backup restored into Docker stays reachable and a Docker backup restored on a laptop no longer opens it to every network.
- A backup interrupted while it was being written no longer counts as the newest backup, so the next scheduled backup still runs and older good backups are not pruned for it.
- Files left behind by an interrupted backup, restore, chapter download, page check or failed Health repair are now cleaned up after a day.
