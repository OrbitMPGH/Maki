# Maki on Weblate

Weblate lets people who speak these languages fix the machine translations without opening a pull
request. The project is <https://hosted.weblate.org/projects/maki/>, on Hosted Weblate's free libre
plan (Maki is GPL-3.0 and public); self-hosting differs only in the URL. This file records the setup
so it can be checked or rebuilt. The app ships in eleven languages without it.

## How it coexists with machine translation

| PO file | Weblate | meaning |
|---|---|---|
| `#, fuzzy` | "Needs editing" | machine-written, unchecked |
| no flag, has text | translated | a person confirmed it, or Weblate pushed it |
| empty | untranslated | falls back to English at runtime |

So Weblate showing each language at about 1% is expected: machine output counts as "Needs editing"
until a person approves it.

`validate.mjs` enforces against `git HEAD` that only empty or fuzzy entries are written, so a
machine run and a Weblate contributor cannot clobber each other. One operational rule: **merge
Weblate's open pull request before starting a translation run.**

## Project setup

One project, two components (the catalogues are keyed differently), both tracking `dev`.

### `maki-frontend`

| field | value |
|---|---|
| File format | `gettext PO file` |
| Filemask | `locales/*/client.po` |
| Language filter | `^(?!en$).+$` |
| Monolingual base file | *(empty)* |
| Template for new translations | *(empty)* |

msgid is the English (`lingui extract` generates it), so Weblate shows it as the source string.
`locales/en/client.po` stays in the repo (Lingui's source locale; extract regenerates it); the
language filter stops Weblate raising "Duplicated translation" on it.

### `maki-backend`

| field | value |
|---|---|
| Repository | `weblate://maki/maki-frontend` (one clone) |
| File format | `gettext PO file (monolingual)` |
| Filemask | `locales/*/server.po` |
| Monolingual base file | `locales/en/server.po` |
| Edit base file | off |
| Manage strings | off |

msgid is a dotted key (`error.series.notFound`); the English is the msgstr in
`locales/en/server.po`, which monolingual PO shows as the source string. The base file is read-only
here because C# names the keys and `LocalizationCatalogTests` holds the English to them; edit it in
the repo.

### Both components

- **Translation flags**: `icu-message-format`. The one that matters: Weblate's ICU checks tell a
  contributor who drops `{count}` or leaves Polish without `few` immediately.
- **Adding new translation**: "Disable adding new translations". The eleven languages are fixed by
  `SupportedLanguages.All` and `frontend/src/i18n.ts`; a new one would never load and would fail
  `LocalizationCatalogTests`.
- **Version control system**: GitHub (via Weblate GitHub app). It pushes to a fork and opens a PR
  against `dev`; the push branch field is locked.
- **PO line wrap**: "Only wrap lines at newlines", as Lingui writes. The 77-column default rewraps
  every file; "No line wrapping" puts the header on one line, which Lingui parses as empty. Either
  fails CI's `lingui extract` + `git diff` step.
- **Comment order**: every `#.` line before the `#:` references, as Weblate and
  `sync-server-keys.mjs` write it. Any other order gets fully rewritten by the first Weblate edit,
  which then conflicts with the next sync.
- **Set "Last-Translator"**: off; it writes the committer's name and email into every header.
- **Repository browser**: `https://github.com/OrbitMPGH/Maki/blob/{{branch}}/{{filename}}#L{{line}}`
  on `maki-backend`; on `maki-frontend` the same with `frontend/` before `{{filename}}` (Lingui's
  references are relative to `frontend/`). It links the `#:` references, the most useful part of
  the file: the same English word can be a nav tab in `nav.ts` and a failure sentence in
  `DownloadQueueService.cs`, translated differently.

### GitHub webhook

`https://hosted.weblate.org/hooks/github/`, content type `application/json`, push events only.
Without it Weblate fetches nightly without merging, and both components show "Repository outdated"
after every push to `dev` until someone clicks Update.

If a merge fails: **Discard local changes**, then **Rescan** if counts look stale. Never **Reset and
reapply translations** or **Synchronize**: both write Weblate's copy of every string over the repo,
and an older copy blanks every machine translation added since (PR #165 did this to about 8,000
entries). Copy reviewed strings out of the failed commit by hand first.

## Glossary

The Weblate glossary is not in the repo. It holds `glossary.md`'s never-translate terms (product and
feature names, formats, services, source sites, demographic tags) as untranslatable, plus Home and
Discover with each language's word. The loanword and jargon lists are left out on purpose: whether
they translate depends on the language. When `glossary.md` changes, update it to match. Point
contributors at `glossary.md` for the reasoning and tone.

## What CI guarantees

`npm run i18n:validate` runs on every PR and rejects a dropped placeholder, a missing plural
category, unbalanced ICU, an em dash or an overwritten reviewed translation;
`LocalizationCatalogTests` rejects key drift from English. So translators can get commit access in
Weblate without anyone reading their languages to check.
