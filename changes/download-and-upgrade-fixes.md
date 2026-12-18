---
type: fix
section: Downloads
---
Fixed several download and upgrade problems:

- A torrent added from a link without a hash could import another queued release into the wrong series.
- Deluge could stop labelling downloads until the next restart after a brief error, after which those torrents were no longer found.
- Reordering a queue of more than 200 downloads mixed up the order of the downloads further down.
- Dragging a download in an Activity list that was out of date could change that download's priority.
- An automatic volume upgrade replaced a file you protected after it was grabbed. It now leaves protected files alone, and waits for you when nothing is left to replace.
- An automatic upgrade that could not place its files was grabbed again every week.
- Volumes with AVIF pages could not be measured, so their automatic upgrades always waited for review.
- A release whose indexer gave no size could be grabbed automatically past the size limit.
