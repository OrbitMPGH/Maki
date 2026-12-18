---
type: security
---
Closed several ways one request, image or account could reach further than it should.

- Images from sources and search covers that claim enormous dimensions are no longer decoded, so one crafted image cannot use up the server's memory.
- Creating an API key or OPDS token on a single sign-on account needs a recent sign-in in the same browser session, not anywhere on the account. Sessions from before this update sign in again once to create one.
- Readers limited to some library folders no longer see tag names used only in folders they cannot open.
- "More like this" no longer shows the title and cover of a series above a reader's content rating.
- Discover searches are cut to 2,000 characters and request notes are limited to 1,000.
- Updated the .NET packages with published security advisories, including ASP.NET Core Identity's Entity Framework store.
- Restoring a deleted Library filter can no longer stop everyone from saving filters.
