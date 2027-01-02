---
title: Built-in sources
description: The sources that ship with Maki, Suwayomi extensions and custom sources.
---

Sources are built into Maki, so there are no extensions to install. If you run
[Suwayomi](/Maki/guides/sources/suwayomi/), Maki can also use the sources of its installed
extensions. A site that isn't built in can be added as a
[custom source](/Maki/guides/sources/custom-sources/).

## Source list

| Source | Notes |
|---|---|
| MangaDex | Official API, language filter, preferred and blocked [scanlation groups](/Maki/guides/sources/choosing-sources/#scanlation-groups-on-mangadex) |
| MANGA Plus | Official (Shueisha), language-specific mappings; chapters for subscribers only are listed but locked, and download from another source or wait |
| WEBTOON | Official (webtoons.com), ORIGINALS and CANVAS in en, id, th, es, fr, zh-Hant, de |
| Naver Webtoon | Official (comic.naver.com), Korean, WEBTOON tier only |
| Voyce.me | Official English webcomics; coin-locked chapters are listed but locked, and download from another source or wait |
| Tapas | Official English webcomics; paid and wait-until-free episodes are listed but locked, and download from another source or wait |
| GigaViewer sites | Official Japanese: Shonen Jump+, Comic Days, Sunday Webry, MAGCOMI, Tonari no Young Jump, Comic Zenon, Kurage Bunch (free episodes only) |
| KadoComi (Comic Walker) | Official, Japanese |
| MangaPill | |
| Weeb Central | FlareSolverr when challenged |
| MangaFire | Language filter, requires [FlareSolverr](https://github.com/FlareSolverr/FlareSolverr) |
| TCB Scans | Domain override via `MAKI_SOURCE_TCBSCANS_BASEURL` |
| Asura Scans | Manhwa/manhua |
| Flame Comics | Manhwa/manhua/manga, FlareSolverr when challenged |
| TopManhua | Manhwa/manhua, requires FlareSolverr |
| MangaKatana | |
| MangaKakalot | Requires FlareSolverr |
| Atsumaru | atsu.moe |
| MangaTaro | English aggregator, scanlation group per chapter |
| Dynasty Scans | English, yuri |
| Toonily | Manhwa, adult, requires FlareSolverr |
| Manhwa18.net | Adult, requires FlareSolverr |
| Baozi Manhua | Simplified Chinese manhua, FlareSolverr when challenged; chapters may not download from the Windows app |
| Manhuagui | Simplified Chinese, mirror override via `MAKI_SOURCE_MANHUAGUI_BASEURL` |
| Manga Livre | Brazilian Portuguese |
| Taiyō | Brazilian Portuguese |
| ManhwaWeb | Spanish |
| Olympus Scanlation | Spanish, requires FlareSolverr |
| Anime-Sama | French, requires FlareSolverr |
| Manga-Tube | German |
| MangaWorld | Italian |
| MangaLib | Russian |
| MangaDenizi | Turkish |
| Shinigami | Indonesian, manhwa/manga |
| Cứu Truyện | Vietnamese, FlareSolverr when challenged, mirror override via `MAKI_SOURCE_CUUTRUYEN_BASEURL` |
| Team-X | Arabic, requires FlareSolverr; the domain rotates, override it with `MAKI_SOURCE_TEAMX_BASEURL` |
| Sen Manga | Japanese raws |
| Rawkuma | Japanese raws, requires FlareSolverr, mirror override via `MAKI_SOURCE_RAWKUMA_BASEURL` |
| Madokami | Single chapters and whole volumes, needs a [Madokami login](#madokami) |

## Madokami

Enter your Madokami username and password under **Settings → Downloads → Madokami**. The source
switches on once they are saved.

![The Madokami card in Downloads settings with a username, a hidden password and a Connected status](../../../../assets/ui/settings/madokami.webp)

Single chapters download like those of any other source. Its digital ones go ahead of your
source order unless another source measures better, except on a series set to manual priority.

Whole volumes are listed under Madokami in the Sources section of a series. **Grab** downloads one,
and the block button keeps Maki from taking it on its own. The volume search and **Search releases**
pick from them too, with or without an indexer. A volume is imported like a torrent, so it replaces
your files only when your upgrade settings or you allow it.

![The Sources section with Madokami opened to its volumes, each with its chapters, size, date and a Grab button](../../../../assets/ui/series/madokami-volumes.webp)

### Volumes instead of chapters

**Download a volume instead of its chapters**, under **Settings → Downloads → Sources → Whole volumes**, is off by
default. With it on, downloading the next chapters, everything wanted or a Smart Download top-up takes
a whole volume when it is a better copy than the chapters' own source has. It fills only chapters you
are missing and replaces no files. If the volume fails, its chapters download one by one. A series set
to manual priority never uses it.
