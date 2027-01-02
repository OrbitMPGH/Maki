---
title: Administration
description: Users, security, backups, notifications, interface and the REST API.
---

## Multi-user

Per-user history, preferences and tracker accounts over one shared library, with per-root-folder
access grants. While only one account is enabled, single-user mode hides requests, leaderboards and
the other multi-user parts. See [Multiple readers](/Maki/guides/running/users-and-access/).

## Security

Two-factor authentication, per-user API keys, HTTPS enforcement, trusted proxies, lockout and
OpenID Connect single sign-on. See
[Exposing Maki to the internet](/Maki/installation/reverse-proxy-https/).

An opt-in access log can feed CrowdSec or fail2ban. See
[Access log and CrowdSec](/Maki/installation/access-log-crowdsec/).

## Logs

Admins can read Maki's logs under **Settings → System → Logs**. **Open log viewer** shows new lines live,
or the files from earlier days. Filter by level or component, search, open the details under an error,
and download one file or all of them as a zip.

![Log viewer with level, component and search controls above the log lines, one error open to show its details](../../../assets/ui/settings/log-viewer.webp)

**What is written** sets the log level, which requests are logged, what counts as a slow request, and how
large and how many log files to keep. These apply without a restart, except to the
access log: turning it on or off, and its file limits, need one.

## Backup & restore

One-click zip of database and settings, plus an automatic safety backup before every schema
migration. See [Backup & restore](/Maki/guides/running/backup-restore/).

![Backup and restore card with a warning that backups hold API keys and passwords, the latest automatic backup, Back up now and Restore from file buttons, a Back up on a schedule switch and a Backups to keep field](../../../assets/ui/settings/backup.webp)

## Notifications

Outbound events (new chapters, download results, health warnings and more) go to Discord, Telegram,
Slack, Notifiarr, ntfy, Gotify, Pushover, Apprise or a plain webhook.

![Notification connections card with a Discord #manga connection marked Failing, a Home Assistant webhook marked Healthy, and an Add connection button](../../../assets/ui/settings/notifications.webp)

Connections can be scoped to user tags so each person only hears about their own series. Each user
picks which events show in the bell and which push to their devices.

![Notifications card with Show a popup when a notification arrives, Which series notify me set to Every series, and an Events row with a Bell summary and a Push summary](../../../assets/ui/settings/notification-prefs.webp)

## Interface

- Eleven UI languages.
- Eight accent colours (Blush by default) and nine backgrounds, including Cover tint (takes the
  colour of the cover on screen), OLED black and the light Paper.
- The sidebar can collapse into a slim header. On a phone, a bar at the bottom holds Home, Library,
  Discover, Search and **Menu**, which opens the rest.
- Page transitions can be turned off or sped up under Settings, Preferences, Motion.
- The sign-in page can show a blurred mosaic of Safe-rated covers. Admins turn this on under
  Settings, Users & security, Sign-in page.

![Appearance settings with six dark backgrounds including Cover tint and OLED black, Light, Paper and Match system, eight accent colours with Blush selected, and Motion switches for page transitions, moving covers and faster animations](../../../assets/ui/settings/appearance.webp)

## Accessibility

**Settings → Preferences → Accessibility** is saved for each device:

- Text size from 100% to 200%, wider text spacing and a more readable font (Atkinson Hyperlegible).
- High contrast and reduced transparency, which can follow the system.
- Colour-blind palettes for red-green and blue-yellow. They change statuses, content ratings, source
  quality and charts, and status dots get different shapes.
- Larger controls and underlined links.
- How long popups stay: standard, longer, or until you dismiss them.

![Accessibility card with Text size, High contrast, Colour-blind palette, Reduce transparency and Notification timing choices above switches for Larger controls, Underline links, Readable font and Wider text spacing](../../../assets/ui/settings/accessibility.webp)

## REST API

Available at `/api/v1` with `X-Api-Key` auth. Swagger is served at `/swagger` when running in the
Development environment.
