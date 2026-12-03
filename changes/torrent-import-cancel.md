---
type: fix
section: Downloads
---
Fixed a torrent download removed or cancelled while it was being imported still being imported and marked as completed. Removing one mid-import now asks you to wait for the import to finish, Clear leaves it to finish, and a download cancelled just before its import starts is no longer imported. The torrent check also no longer stops when a download is removed while it runs, and no longer marks a download you removed or cleared meanwhile as failed or waiting for import, notifies about it or turns its release down.
