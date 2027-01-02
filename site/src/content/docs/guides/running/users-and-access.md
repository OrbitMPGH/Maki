---
title: Users and library access
description: Per-user data, library access and Kavita.
---

Each account has its own reading history, preferences and tracker connections. The library is shared:
one copy of the files and one set of series and chapters, so a second reader costs no disk.

- **Per user:** read state and resume position, reading status, bookmarks, ratings, reader defaults and per-series
  overrides, saved filters, start page, Home layout, title language, series-page rails,
  content-rating ceiling, OPDS feed, and the tracker accounts (AniList, MyAnimeList, Kitsu,
  MangaUpdates, MangaBaka) your progress is sent to. Ratings land on *your* tracker profile.
- **Shared, admin-only:** root folders, download clients and indexers, sources and their priority,
  metadata and recommendation settings, notifications, backups, and tracker app registrations. The
  client ID and secret are shared, but each person connects their own account.

## Library access

Access is granted per root folder under **Settings → Users & security**. An account with no grants
sees an empty library. Series, chapters, covers, search, OPDS and KOReader sync all respect it, and
the same grants decide where someone with the **Add series** permission may add a title.

![The Add user dialog with username, display name and password fields, the Administrator switch, permission checkboxes for Library, Downloads and Reading and sharing, and Library access with a maximum content rating and Access all root folders](../../../../assets/ui/settings/user-editor.webp)

The **Import library** permission covers the library import and **Manual import**. Admins can browse
anywhere on the server there. Other users with the permission can only browse inside the root
folders they were granted.

## Single-user mode

While only one account is enabled, Maki hides requests, leaderboards and the other multi-user parts.
It switches off by itself when a second account is enabled. The switch is at the top of
**Settings → Users & security**.

## Requests

Someone without the **Add series** permission can ask for a series, on the Requests page or from
Discover. If someone else already asked for it, Maki offers **Me too**: both are on one request and
both hear the answer. Only admins see who asked. The Requests page shows how far each request is, and
**Take back** withdraws one that is still waiting.

Admins answer on the request's card, under **To decide**. Approved ones move to **On their way** and
then **Done**. **Not this one** asks for a reason, which the person reads, or
**No reason**. **Keep it for later** puts the request away for a month. Whoever asked reads "Not yet"
until then, and the request comes back to the admins with a notification.

## Login names

Someone without a display name shows up as "Another reader" to other people, on shared
[chapter notes](/Maki/guides/reading/chapter-notes/), reply notifications, the leaderboard and
metadata history. **Show login names to everyone** under **Settings → Users & security**, off by
default, shows their login name there instead. Anyone who can sign in then sees every username.

## Kavita

Kavita is one server with one API key, so everything it reports is a single person's reading.
**Settings → Integrations → Kavita**, field **Attribute Kavita's reading to**, chooses which Maki
account that is (unset means the first admin). Only that account can sync read status with Kavita.
