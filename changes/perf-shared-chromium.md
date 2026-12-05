---
type: improvement
section: Sources
---
MangaFire and TopManhua now share a single headless browser process using isolated contexts instead of running two Chromium process trees side by side, cutting peak memory and avoiding cold browser relaunches when switching between them. TopManhua also uses a smaller viewport during image capture to reduce renderer memory.
