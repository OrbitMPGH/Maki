---
type: fix
section: Library
---
Fixed several problems in page conversion, upscaling and credit groups.

- A page too large for the server's memory no longer crashes it again on every restart: after two interrupted tries the file is left as it was and admins get a notification.
- PNG pages with transparency stay within page conversion's memory budget when converted to AVIF.
- Saving the upscaling card with no model ticked is refused instead of quietly turning Maki 2x back on and downloading it.
- The upscaling setup's GPU test no longer fails while a background GPU check runs.
- Previewing a page conversion plan whose colour target differs from the black-and-white one no longer fails.
- Applying credit groups no longer gives an upgraded or re-downloaded chapter the group found on its old file.
