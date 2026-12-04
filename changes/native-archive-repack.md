---
type: improvement
section: Library
---
Importing large compressed `.7z`, `.cb7`, `.rar` and `.cbr` archives uses bundled native 7-Zip in a short-lived child process instead of holding large LZMA or RAR5 dictionaries on Maki's managed heap. Solid multi-archive imports finish faster with roughly half the combined peak memory, and dictionary memory returns to the operating system as soon as each archive finishes.
