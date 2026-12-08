# Maki translation glossary

Terms and tone for anyone, human or model, translating Maki's interface.

## Never translate

Product, format, protocol and site names. Translating one makes the string wrong. Keep exact
spelling and capitalisation.

- **Maki and its features**: Maki, Rewind, Smart Download, Main, Smart
- **Formats and protocols**: CBZ, CBR, ComicInfo.xml, OPDS, EPUB, PDF, ZIP, RAR
- **Services**: MangaBaka, Kavita, Prowlarr, qBittorrent, FlareSolverr, Kitsu, AniList,
  MyAnimeList, MangaUpdates, Discord, Suwayomi, Tachiyomi, SignalR, Quartz
- **Sources**: MangaDex, MangaPill, Weeb Central, MangaFire, MangaPlus, TCB Scans, Asura, WEBTOON,
  Flame Comics, TopManhua, Atsumaru

Main and Smart are the two download modes. They look like adjectives; translating the dropdown
value while the explanation quoted the English left users unable to tell which option it meant.
Keep both in English everywhere. Rewind is the year playback the Stats page launches, a name like an
album title, with no nav tab to match.

## Loanwords unless the language has a settled form

manga, manhwa, manhua, OEL, one-shot, scanlation, tag, chapter, volume

Use the English unless readers of this kind of software expect an established native term; never
invent one. Chapter and volume do translate in most languages: follow what manga readers there say.

## Page names translate, consistently

Health, Settings, Stats, Library, Reader, Downloads, Home and Discover are ordinary words and
translate. Home and Discover use these words in the nav and in every sentence that mentions them:

| | Home | Discover |
|---|---|---|
| de | Start | Entdecken |
| fr | Accueil | Découvrir |
| es | Inicio | Descubrir |
| pt-BR | Início | Descobrir |
| pl | Start | Odkrywanie |
| ru | Главная | Обзор |
| tr | Ana Sayfa | Keşfet |
| ja | ホーム | 見つける |
| zh-Hans | 首页 | 发现 |
| ko | 홈 | 탐색 |

Polish and Russian decline them (Odkrywania, Обзоре): the stem must match, not the ending. Japanese
quotes a UI name inside a sentence (「見つける」, like 「Add Series」), but the tab is the bare word.
Where Home's word would collide with the phrase for "start page", reword that phrase instead
(de Einstiegsseite, pl strony początkowej).

**The rule is consistency, not English.** Use the nav's word for a page everywhere the text
mentions it. Explaining a screen by a name it does not have is the most common defect so far (Main,
Smart, Discover, Home, Stats).

## Terms that need care

- **streak**: consecutive days of reading. The literal word collides with "series" in several
  languages, and some strings use both, so pick one that cannot be confused (Italian "sequenza", not
  "serie").
- **seed**: the title a recommendation set was built from, and separately the BitTorrent sense. Use
  different words; if the torrent sense borrows the English, translate the recommendation sense.
- **Suggestive**: content rating between Safe and Erotica, meaning mildly sexual. False friend: the
  Romance and Slavic cognates often mean "evocative" or "striking". Use your language's word for
  mildly sexual content.
- **Watched**: the reader has seen the anime adaptation. Use the sense of having watched a show, not
  monitoring for new chapters (the CJK catalogues get this right).

## Genre and demographic tags

Keep as loanwords: Isekai, Josei, Seinen, Shoujo, Shounen, Mecha, Ecchi, Harem, Boys Love, Girls
Love, OEL.

Translate to the word manga readers use for the genre, sometimes the English: Action, Comedy,
Drama, Horror, Mystery, Romance, Sci-Fi, Slice of Life, Sports, Thriller. The entry is the bare word
with no context, so avoid the unrelated everyday sense: Action became the button sense "Aktion"
(de), "Åtgärd" (sv) and "작업" (ko), where the genre is "Action", "Action" and 액션. Check Drama,
Mystery, Historical and Sports for the same trap.

## Self-hosting and protocol jargon

indexer, seed (torrent sense), client secret, scope, personal access token, claim, webhook, token

Use what people running this kind of software in the language write, usually the English. Same
choice every time.

## Tone

- **No em dashes**: use the language's normal punctuation. The validator rejects them.
- **Plain, direct sentences**: a developer explaining to a colleague, not marketing or formal docs.
- **No padding**: no equivalent of "please note that", "it is worth mentioning", "simply".
- **Register**: what comparable self-hosted software uses. Usually informal address for European
  languages; polite-neutral, not honorific, for Japanese and Korean.

## Mechanics

- **Placeholders `{name}` survive exactly**: same set, same spelling. Word order around them is
  free (`{service}` at the end of a German sentence is correct).
- **Plurals cover every CLDR category the language uses**, not English's two: Polish and Russian
  `one few many other`, Japanese, Korean and Chinese only `other`. `#` prints the number; keep it.
  The most common mistake; the validator names missing categories.

  ```po
  msgid "{count, plural, one {# chapter} other {# chapters}}"
  # pl
  msgstr "{count, plural, one {# rozdział} few {# rozdziały} many {# rozdziałów} other {# rozdziału}}"
  # ja
  msgstr "{count, plural, other {#章}}"
  ```

- **Keep the English's leading and trailing whitespace** and the case of the first character ("Add
  series" stays capitalised).
- **`<0>`, `<1>` are markup anchors** (link, bold), not text: keep them paired and move them to wrap
  the equivalent words.

## When you are not sure

Leave the entry empty and report its key and why. Empty falls back to English, visibly incomplete
and fixable; a confident wrong guess looks finished and nobody here reads these languages well
enough to catch it. Good reasons: the English is ambiguous without seeing the screen, a term of art
you cannot place, grammar that depends on what fills a placeholder.
