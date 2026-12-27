---
type: fix
section: Settings
---
The Docker image starts with `--user` (or `runAsUser` in Kubernetes) as well, instead of stopping at the ownership of `/config`.
