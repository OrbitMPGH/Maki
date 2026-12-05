---
type: improvement
section: System
---
JPEG XL encoding now streams output directly instead of buffering full frames, and archive health verification streams large pages in small chunks with hardware CRC checks, cutting peak memory during upscaling, page conversion, and health scans while running faster.
