---
type: breaking
section: Accounts
---
Live updates now refuse connections opened from pages on other sites. If Maki runs behind a reverse proxy, the proxy must pass on the original `Host` header (with the port, if it is not 80 or 443), or live updates stop working. Nginx needs `proxy_set_header Host $http_host;`.
