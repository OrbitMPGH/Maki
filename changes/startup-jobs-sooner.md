---
type: improvement
section: System
---
Background work after a restart finishes much sooner. The startup jobs now run one after another instead of waiting for fixed times, so the first check for new chapters starts within a couple of minutes of boot instead of after 20, and the upgrade scan and the rest of the startup work follow within about ten minutes instead of up to half an hour.
