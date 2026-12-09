---
type: security
section: System
---
ComicInfo files, backup manifests and the archive entries copied when Maki rewrites a file are now read with size limits, so a crafted archive can no longer make Maki read an unbounded amount into memory. OPDS addresses in the access log's referrer field are now masked like the request path. Saving the OPDS password is rate limited like sign-in.
