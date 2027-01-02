---
type: improvement
section: Settings
---
Maki no longer starts on a config folder that another running Maki uses, and says so in the log. Two on one folder can undo each other's file moves. When you replace a running Maki, the new one waits up to 45 seconds for the old one to stop. Versions before this one do not take part, so stop the old Maki yourself before you start this version on the same folder.
