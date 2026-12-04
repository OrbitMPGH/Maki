---
type: improvement
---
Reduced network transfer across covers, API responses, fonts, and offline caching. Local and Discover covers now serve WebP sized for the screen, unchanged API requests revalidate with 304 responses instead of resending bodies, and the service worker precaches only what offline reading needs and reuses unchanged assets on upgrades.
