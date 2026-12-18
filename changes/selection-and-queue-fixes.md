---
type: fix
section: Downloads
---
Fixed bulk actions and large download queues.

- On the series page and in the Library, rows hidden by a filter, a search or a collapsed volume or group drop out of the selection, so Delete files, Remove chapters, Download and Remove only act on rows you can see.
- A download of more than 200 chapters no longer scrambles the Activity list or inflates its total, and the In progress and Queued counts cover the whole queue.
- On the series page, chapters queued past the first 200 show as queued, and "Download wanted" no longer counts them as missing.
- Remove failed checks the count again before removing, so failures that arrived after the dialog opened are not removed without being counted.
