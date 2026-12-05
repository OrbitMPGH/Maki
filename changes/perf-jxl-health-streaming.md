---
type: improvement
section: System
---
JPEG XL encoding now uses seek-based streaming output to lower peak memory, and archive health verification streams large pages in 64 KB chunks with hardware-accelerated CRC checks.
