---
type: fix
section: Health
---
Fixed a health scan that kept failing on a very large library, or after a large library folder was removed, and held back every later scan. A scan that fails three times in a row is now given up and listed as failed.
