---
title: Kavita alongside Maki
description: Share one library folder with Kavita, and keep scrobbling and read status in step between the two.
---

Maki writes plain CBZ files with ComicInfo.xml, so Kavita can read the same library. Connecting
Kavita is optional. It lets Maki ask Kavita to scan new files, send covers and metadata, and keep
read status in step.

## Share the library folder

Point Kavita and Maki at the same folder. In Docker that means mounting the same host folder into
both containers. See [Docker Compose](/Maki/installation/docker-compose/) and
[Volumes and permissions](/Maki/installation/volumes-and-permissions/).

Under **Settings → Integrations → Kavita**, enter the URL and API key (in Kavita under **User
Settings → 3rd Party Clients**). The key must belong to a Kavita admin: Kavita refuses scans, covers and
metadata from any other. If Kavita sees the folder under a different path, which is common
in Docker, also set the path mapping:

- **Path as Maki sees it**: the library folder as Maki sees it.
- **Path as Kavita sees it**: the same folder as Kavita sees it, for example `/manga`.

![Kavita card with URL, API key, Path as Maki sees it and Path as Kavita sees it fields, a Connected status, Attribute Kavita's reading to set to Lowest-numbered admin, and the Manga library picked for scrobbling](../../../../assets/ui/settings/kavita-connected.webp)

## What Maki does on its own

Once Kavita is connected, none of this needs a switch:

- After a download, import or move, Maki asks Kavita to scan that series folder. Kavita runs the scan
  about a minute later. If the request fails, Maki tries again after one, two and four minutes.
- Chapter files carry your Maki tags in ComicInfo's SeriesGroup field, so Kavita can build
  collections from them. Changing a tag rewrites no files: new downloads get the current tags, and
  the ComicInfo bulk action brings existing files up to date.
- Once Kavita has created the series, Maki sends the MangaBaka poster as its cover, the web links, the
  year and the publication status. A cover, year or status you locked in Kavita stays, and so do links
  you added there. The exception is a Hiatus or Cancelled lock from before Maki first sent the series: it
  is taken for Maki's own. A cover you choose in Maki later replaces the one in Kavita.
- Reading in Kavita is scrobbled to your trackers, checked every 30 minutes by default. **Sync now**
  on the Scrobble page checks straight away. See [Trackers](/Maki/features/trackers/).

Maki matches a series to its Kavita counterpart by title or folder name, ignoring punctuation. If Kavita
has a series of the same name in a different folder, Maki leaves it alone. A
Kavita series with a very different name does not link to a series in Maki.

## Read status

Under **Settings → Reading → Kavita read status**:

- **Send read marks to Kavita** sends reads from Maki to Kavita. It only applies to series
  that match a Kavita series. Volumes stored as one file are sent as far as you have read them without
  a gap.
- **Take read marks from Kavita as they happen** pulls reads from Kavita live. Kavita
  only sends reading updates to admin accounts, so the API key must belong to a Kavita admin. Maki
  shows a message when it does not.
- **Import read status** copies read state from Kavita once. It is safe to run again, and it never
  marks anything unread. Kavita does not say when those chapters were read, so the import does not
  add them to Rewind.

![Kavita read sync card with the Send read marks to Kavita and Take read marks from Kavita as they happen switches, and an Import read status button](../../../../assets/ui/settings/kavita-sync.webp)

## One Kavita account

Kavita has one API key, so its reading belongs to one Maki account. Choose it under **Settings →
Integrations → Kavita → Attribute Kavita's reading to**. If empty, the lowest-numbered admin is
used. Only that account imports from Kavita or pushes reads back. If the read sync switches say
**Kavita's reading belongs to another Maki account**, the chosen account is not yours.

**Scrobble reading from these libraries** in the same row limits which Kavita libraries are read.
Leave it empty to read all of them.
