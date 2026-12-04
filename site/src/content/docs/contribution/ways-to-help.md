---
title: Ways to help
description: How to report a bug, request a feature, ask a question or help with translations.
---

## Report a bug

Open **Help & feedback → Report a bug** at the bottom of Maki's sidebar. It opens the bug template on GitHub with your Maki version filled in. You can also start one from the [issues page](https://github.com/OrbitMPGH/Maki/issues/new/choose). Blank issues are off, so the bug template is the only way in. It asks for:

- **What happened** and what you expected. Rough notes are fine.
- **Steps to reproduce.**
- **Maki version**, shown at the bottom of the sidebar.
- **How it is installed:** Docker, Windows app, Linux tarball, bare install, built from source, or not sure.
- **Logs.**
- **Screenshots or anything else.**

Steps to reproduce matter most. List what you did in order, starting from a state anyone can reach, such as a fresh library with one series.

An admin can download the logs from **Settings → System → Logs**. They are also in `/config/logs` in Docker and `%LOCALAPPDATA%\Maki\logs` for the Windows app. Paste the `[ERR]` or `[WRN]` lines from around the time of the problem, with a little context.

:::caution
Scrub API keys, passwords and tokens from logs and screenshots before you post them.
:::

Do not report security problems in a public issue. Use the [private security advisory form](https://github.com/OrbitMPGH/Maki/security/advisories/new) instead.

## Request a feature

Use the feature request template. Describe what you do today and why it gets in the way. A well-described problem is more useful than a finished design.

For a new site, use the **New source request** template. Only the site URL is required. Add the languages, whether it sits behind Cloudflare, and whether it has a public API if you know.

## Ask a question

Use [GitHub Discussions](https://github.com/OrbitMPGH/Maki/discussions) for setup help, ideas and anything that might not be a bug.

## Translate

No code needed. See [Translating Maki](/Maki/contribution/translating/) for Weblate and the PO files.

## Change the code

Start with [Development](/Maki/contribution/development/) to get a build running, then the [Architecture tour](/Maki/contribution/architecture/), and [Pull request conventions](/Maki/contribution/pull-requests/) before you open a pull request.
