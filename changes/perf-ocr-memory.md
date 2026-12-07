---
type: improvement
section: System
---
Credit page OCR uses less memory, runs faster on standard and tall pages, and reloads faster after idle pauses. Tall webtoon strips are read a piece at a time instead of decoded whole, very wide banners are recognised in smaller batches, and its largest working buffer is freed after every page and the rest after each scanned chapter, while the models stay loaded.
