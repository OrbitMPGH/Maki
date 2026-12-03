---
type: fix
section: System
---
Fixed CrowdSec banning signed-in readers when it also reads the reverse proxy's log. The shipped CrowdSec files gain a second whitelist that leaves Maki's requests in the proxy's log to Maki's own access log. Set your Maki host name or Traefik router name in it when you copy it over. The access log page in the docs covers each proxy.
