<!--
Title: Conventional Commits, `<type>(<scope>): <summary>`, e.g. `feat(activity): group the history by series`.
See CONTRIBUTING.md "Pull request titles". Release PRs are titled `vX.Y.Z`.

Reviewers of this PR are agents. They read this body, then the diff. Write only what the diff
can't tell them: don't restate hunks, list every file, or repeat what CI checks. Stay under 300
words; go longer only for a migration, an API contract change or a release. Delete these comments.
-->

## Intent

<!-- What this does and why, in one to three sentences. For a fix: the symptom and the root cause. -->

Closes #

## How to read it

<!-- Where to start, then only the decisions the diff can't show: rules, thresholds, ordering,
alternatives you rejected. Name the `docs/agent-notes/*.md` files that apply. -->

**Start reading at:** `path/to/File.cs`

## Touches

<!-- List only the ones that apply, a sentence each, or leave "None": migration, files on disk
(library, downloads, covers, config dir), settings or config, API contract (REST, SignalR, OPDS,
Komga, KOReader, Mihon), auth or permissions, background jobs, performance on a NAS-sized library,
user-facing strings. -->

None

## Verification

<!-- What you ran or checked by hand, one line each with the result. Then what you did not check;
a reviewer looks there first. -->

- **Not checked:**

## Review focus

<!-- Optional. The part you're least sure of, and anything left out on purpose so it isn't reported
as missing. Delete the section if nothing stands out. -->
