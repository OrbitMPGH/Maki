---
type: fix
section: Interface
---
Fixed controls that stayed stuck or silent after a request failed, errors that showed twice, and wording that said the wrong thing:

- Rating prompts, Reading status, Reader profiles, Import lists and page conversion show placeholder rows while they load and a Retry when they fail, instead of switches that stay greyed out.
- Play Rewind says when its year could not load instead of doing nothing, and the creator filter says it is searching, or why the search failed, instead of "No matches".
- A failed import plan, release search, rating import, series preview, declined-release change, root folder add or tag change now shows its error once, in red, where it happened, instead of also as a toast. Custom rail save errors show above the buttons rather than under the name.
- On a phone, Scrobble shows when each sync happened, and step warnings in wizards stay visible.
- The Discover preview reader follows your page background, and its close button and Paged / Scroll switch are readable on the dark bar.
- The next-chapter hint in the vertical reader sits above the toolbar, shows a spinner while the chapter opens, and no longer points up on the last chapter.
- Archiving a series without removing its files is no longer styled as a delete, Restore says what it will do when nothing is downloaded, and Import says Restore when every picked folder is a restore.
- Smaller fixes: Feeling lucky with one candidate shows its title, Health counts only the checks it lists, the failed-downloads note says how many failed, and the sign-in page says where a two-factor code comes from and no longer flashes the password form on single sign-on instances.
