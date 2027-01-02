---
title: Discover
description: Recommendations, rails and metadata, all computed on your server.
---

## Recommendations

Local ONNX embeddings over the MangaBaka dump find titles similar to your library. Seed them from
your whole library or from specific titles, and filter by year, rating, type, status, genre,
chapter count and content rating. The minimum rating moves in steps that match how scores spread,
and each step says how much of the popular catalogue it keeps. A dial moves the picks from popular
to obscure.

## Search

The search on Discover and **Add series** has two modes:

- **Smart** finds a title, a creator or a story you describe, such as "an ordinary guy who works on
  himself and comes back fit, no magic". What you say to avoid ranks lower, and matching tropes appear
  that you can require or exclude. "Something like Vinland Saga but finished" works too.
- **Title** is a plain title search.

Smart also takes a link. One from MangaBaka, AniList, MyAnimeList, MangaUpdates or Kitsu opens that
series. A link to a series page on one of your sources is matched by its title, then by its author and
artist.

## Discover

![Your taste tab with the biggest themes in large type, tags in most of what you read, tags you seem to avoid, read, rated and thumbs counts, and the start of Recurring themes](../../../assets/ui/discover/taste-top.webp)
<hr>

![How you read on the Your taste tab, with where you usually stop, a typical chapter time, series you slow down for and tear through, your biggest day, and the start of Where your taste has moved](../../../assets/ui/discover/taste-how-you-read.webp)
<hr>

Discover has four tabs:

- **Browse** opens with **Discover Weekly**, up to five new series every Monday, then has recent-reading
  picks, side interests, **Readers like you**, **Trending now**, the catalogue and every genre.
- **Recommended** holds the seeded picks described above. Its second tab, **Related to your
  library** (**Related to your seeds** when you picked titles), lists direct sequels, spin-offs and other related works, with a filter by relation.
- **Your taste** shows reading behaviour, grouped interests, the tags steering your picks and how
  your taste has moved. Each group has **More like this**, which opens Recommended seeded from it.
- **Shortlist** holds titles you saved for later.

![Discover Weekly at the top of the Browse tab, with five covers and the selected pick, Hellsing, open with the reason it was chosen](../../../assets/ui/discover/weekly.webp)

![Another side of your library, with an Iyashikei row drawn from The Fragrant Flower Blooms with Dignity and Yotsuba&! next to a Martial Artist row](../../../assets/ui/discover/side-interests.webp)

Every card shows its rating top left, and titles already in your library carry a check mark top
right. Cards from the recommender say why they are there: a series of yours when one led to the title,
otherwise the tag that fits you, such as "You like Found Family".

Point at a card to get two buttons: **Not for me** and **Shortlist**. On a phone **Shortlist** is always
on the cover, and a long press opens a menu with **Shortlist**, **Not for me** and **Hide this title**. A
right click opens the same menu.

Point at a rail for the arrows on its edges. **Show all**, and the last card of a rail, open the full
list. For the catalogue and genres that is the Add series page with the matching sort and filters. For the other
rails it is a page inside Discover: the filters stay in view, more titles load as you scroll, and Back
returns you to the same spot. **Based on your recent activity** and the themes keep the covers of the
series they go by. Press one to see only its picks.

A rail with one or two titles shares its line with the next one on a computer.

![Show all page of Based on your recent activity with Genres, Creators, Type, Status, Content, Chapters, Year and Rating filters above a grid of titles, each with its reason](../../../assets/ui/discover/show-more.webp)

A detail card opens with a compact header: the reason the card gave (such as "Feels like ...")
above the title, a line with the year, chapters and volumes, and status, content rating and type as
pills. The score says where it stands, such as "8.6 Exceptional" and "Top 1% of popular manhwa"
(8.5 and up is Exceptional, 8.0 Great and 7.0 Good). Each site is one chip with its score. Adding is
one card: **Folder** and **Incognito** show their current setting, **Automation** holds monitoring
and the quality profile, and **Preview first chapter** sits under **Add to library**. The pick at
the top of Discover uses the same header.

![Detail card for Kyojuro Rengoku's Story with the spin-off reason above the title, status, content rating and type pills, a score with site chips, an add card with Folder, Incognito, Automation, Add to library and Preview first chapter, and Synopsis, Tags, Reviews and At a glance panels below](../../../assets/ui/discover/detail-modal.webp)

**Why this pick** names the series of yours that led to a suggestion, up to four tags they share, and
what readers with similar taste did with it. It is not there for titles you searched for.

After you add a title, the message at the edge of the screen follows it: how many sources have it, the
first chapter downloading, then **Read**. **Undo** takes the series out again until a chapter is on disk.

The last page of a preview asks whether you want the rest, with **Add to library**, **Shortlist** and
**Not for me**.

Detail cards also show categorized tags, alternate titles, creators and reviews from AniList and
MyAnimeList, with the most liked Kitsu one-line takes below them. A site that does not answer is
named instead of hiding its reviews. Cards show the publication status as
a disc beside the year and chapter count. Detail cards also have thumbs up and thumbs down, and
after you mark a title seen, a toast offers **Liked it** and **Disliked it**. See
[Tune what you see](/Maki/guides/recommendations/feedback/).

Japanese, Korean and Chinese words in tags, genres and synopses, such as uke, senpai, isekai or
murim, have a dotted underline. Hover, tap or focus one to see what it means, with the original
script and its counterpart where it has one (seme and uke, senpai and kouhai). A tag like "Older Uke
Younger Seme" explains both words at once. Tags also explain English words that mean something of
their own here, such as Omega, Transmigration or Villainess. Nothing is underlined when Maki is in
Japanese, Korean or Chinese.

![Detail card with the pointer on the Shoujo genre chip, showing what Shoujo and Shounen mean with their Japanese script](../../../assets/ui/discover/glossary.webp)

## Where next

A detail card ends with **Where next**: series to hop to, each saying why it is there. The chips
above the cards narrow them to one reason: **Same feel**, **Readers recommend**, **Readers also
finished**, **Deeper cuts**, or more by the same author. Picking a card switches the detail card to that series, and
**Surprise hop** picks one for you.

![Where next at the bottom of the SSS-Class Revival Hunter detail card, with Mixed, Same feel, Readers recommend, Readers also finished, Deeper cuts and More by chips above a row of series, each with its reason](../../../assets/ui/discover/where-next.webp)

Every hop adds a stop to the trail at the top of the card. Step back with the arrow or your
browser's or phone's Back, or select an earlier stop to branch off from there. Open the trail to see
every stop, **Shortlist trail** to save all of them, or **Start over**. Opening a **More like this**
card on a series page starts the trail from your own series.

![The trail open at the top of a detail card with three stops, SSS-Class Revival Hunter, I'm the Max-Level Newbie and a Swordmaster series, and Shortlist trail and Start over buttons](../../../assets/ui/discover/where-next-trail.webp)

## Filter by genre and tag

**Genres and tags** in the filter bar has genre chips (click once to require a genre, twice to
exclude it) and a tag search. Each picked tag gets a row under **Include** or **Exclude**, and
**Any**, **Defining** and **Core** on the row say how strongly a series has to carry it: **Any**
counts every mention, **Defining** needs the tag graded defining or core, and **Core** only core. With two or more tags, choose whether a series needs all
of them or any one. Picking a genre that is also a tag adds it as that tag at **Defining**.

![Genres and tags panel with the genre chips, the tag search and Found Family under Include set to Defining](../../../assets/ui/discover/tag-levels.webp)

The arrow on a tag's row opens its page inside the panel: how many series carry it at each
strength, its subtags, **Exclude instead**, **Remove from filter** and **Hide everywhere on
Discover**. A tag that is a loanword shows its meaning here too.

![Found Family's page in the Genres and tags panel, under Themes and Kinship, with counts for Any strength, Defining or core and Core, and Exclude instead, Remove from filter and Hide everywhere on Discover](../../../assets/ui/discover/tag-page.webp)

The icon at the end of the tag search opens **Browse tags to include** or **Browse tags to
exclude**. The top level shows the tag groups,
each group slides in with the path above it, and your picks collect at the bottom. Searching from
inside a group lists that group's matches first. **Include subtags when adding** picks a tag with
everything under it.

![Browse tags to include with the search box and a grid of tag groups such as Themes, Sexual Content, Work Info and Character Types, with their tag counts](../../../assets/ui/discover/browse-tags.webp)

![Browse tags inside the Themes group, with checkboxes for Romance, Boys Love, Drama, Comedy and more, their series counts and links to their subtags](../../../assets/ui/discover/browse-tags-group.webp)

The **Rules** view builds the same filter as a list of rules, for combinations the simple view
cannot hold. Custom rails and saved filters use the same panel.

## Shortlist

Save titles you might read later without adding them to the library. Covers and the series window
have a save button, saved covers carry a bookmark, and the **Shortlist** tab lists them. Each entry can hold a note.

- Rows show what changed since you saved a title (completed, resumed, on hiatus, cancelled) and
  where you saved it from.
- Adding a title to the library takes it off the shortlist. Hiding it or giving it a thumbs down
  removes it too, and **Undo** brings it back with its note.
- Saving doesn't count as a taste signal for recommendations.
- Tracker [import lists](/Maki/guides/trackers/connect/#importing-your-lists) put **Plan to read**
  entries here.

![Shortlist tab with The Apothecary Diaries under Changed since you saved them, marked On hiatus since you saved it, and Delicious in Dungeon and March Comes In Like a Lion under Waiting for you, each with Preview first chapter and Add to library](../../../assets/ui/discover/shortlist.webp)

## Related works

When the catalogue lists a new sequel, prequel, spin-off or side story of a series you read, you
get a notification that opens it in Discover. Turn it off under Discover in your notification
settings. Series already in your library before the update, and series you add later, don't
announce the related works they already had.

A series page shows them too. With a prequel, a sequel or a main story the row is called **The whole
story**: every linked title in reading order, with "You are here", how far you have read the ones you
own, and **Add** for the rest. With only side stories or spin-offs it is called **Related series**.
**Related series** under Settings, Preferences turns the row off.

## Metadata

One MangaBaka search identifies a series and brings along its MyAnimeList, AniList, MangaUpdates
and Kitsu IDs.

The local [MangaBaka dump](https://mangabaka.org/data/database) (nightly snapshot, about a 350 MB
download and 3.5 GB on disk) answers every metadata lookup, so search and library imports are
instant. A series MangaBaka added after the latest snapshot shows up with the next one.
MangaBaka-original data is [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/).
