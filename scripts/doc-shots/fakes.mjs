// Made-up API answers for states the showcase can't reach on its own. Each export is a list of
// rewrites for a shot's `rewrites`: { match, apply } edits the server's answer, { match, respond }
// replaces it, and `method` (default GET) lets a write return something too.

const ago = (minutes) => new Date(Date.now() - minutes * 60000).toISOString()
const DAY = 60 * 24
const ME = { id: 1, name: 'Maki' }
const RIN = { id: 2, name: 'Rin' }
const json = (re) => new RegExp(re)
const seriesId = (d) => Number(d.url.pathname.match(/\/series\/(\d+)/)?.[1])

// ---- Series page ----

export const seriesFields = (fields) => [{ match: /^\/api\/v1\/series\/\d+$/, apply: (b) => ({ ...b, ...fields }) }]

export const RATING_CHECKPOINT = seriesFields({ rating: null, finished: false, rateHintEligible: false, ratingCheckpoint: 'hooked', provisionalRating: 7 })
export const RATE_HINT = seriesFields({ rating: null, rateHintEligible: true, ratingCheckpoint: null })
export const ARCHIVE_HINT = seriesFields({ archiveHintEligible: true })
export const ARCHIVE_DIALOG = seriesFields({ rating: null, finished: false, provisionalRating: 8 })

export const RATING_HISTORY = [
  {
    match: /^\/api\/v1\/series\/\d+\/rating-history$/,
    respond: () => [
      { rating: 8, final: false, atChapter: 34, origin: 'Checkpoint', createdAt: ago(40 * DAY) },
      { rating: 9, final: true, atChapter: 62, origin: 'Finish', createdAt: ago(3 * DAY) },
    ],
  },
]

export const NEAR_MISS = [
  {
    match: /^\/api\/v1\/sourcemapping\/nearmisses\?/,
    respond: () => [
      {
        id: 1,
        sourceName: 'mangapill',
        sourceSeriesId: 'sousou-no-frieren',
        title: 'Sousou no Frieren',
        url: 'https://mangapill.com/manga/sousou-no-frieren',
        coverUrl: null,
        author: 'Kanehito Yamada, Tsukasa Abe',
        language: 'en',
        description: 'After the party defeats the Demon King, the elf mage Frieren outlives her companions and sets out to understand them.',
        score: 0.52,
      },
    ],
  },
]

export const UNDO_CONVERSION = [
  {
    match: /^\/api\/v1\/series\/\d+\/pageconversion\/history$/,
    respond: () => ({ convertedFiles: 64, savedBytes: 3_221_225_472, restorableFiles: 48, restorableBytes: 2_684_354_560, checkedWith: ['webp:high', 'avif:balanced+png'] }),
  },
]

function releases(d) {
  const P = (vs, ve, score, verdict, reasons, up, met, miss, matched = true) => ({
    span: { volumeStart: vs, volumeEnd: ve, chapters: [], wholeSeries: false },
    tier: 'volume',
    score,
    verdict,
    reasons,
    upgradeCount: up,
    alreadyMetCount: met,
    missingCount: miss,
    titleMatched: matched,
    rivalTitle: null,
  })
  const r = (guid, title, size, indexer, seeders, leechers, parsed) => ({ guid, title, size, indexer, seeders, leechers, protocol: 'torrent', infoUrl: null, parsed })
  return {
    query: 'Kaguya-sama Love is War',
    tried: ['Kaguya-sama Love is War', 'Kaguya-sama wa Kokurasetai'],
    minSeeders: 3,
    releases: [
      r('r1', 'Kaguya-sama - Love Is War v01-07 (2017-2018) (Digital) (1r0n)', 1_620_000_000, 'Nyaa', 64, 2, P(1, 7, 214, 'proposal', ['adds_missing_chapters'], 58, 6, 4)),
      r('r2', 'Kaguya-sama - Love Is War v08 (2018) (Digital) (danke-Empire)', 241_000_000, 'Nyaa', 22, 0, P(8, 8, 188, 'autoGrab', [], 10, 0, 0)),
      r('r3', 'Kaguya-sama - Love Is War v09-v12 (Digital) (1r0n)', 980_000_000, 'Prowlarr: AnimeTosho', 9, 1, P(9, 12, 176, 'proposal', ['over_budget'], 40, 0, 0)),
      r('r4', 'Kaguya-sama - Love Is War v26 (2022) (Digital) (LuCaZ)', 205_000_000, 'Nyaa', 1, 0, P(26, 26, 150, 'ignore', [], 0, 10, 0)),
      r('r5', 'Kaguya Wants to be Confessed To Official Doujin v01 (Digital)', 160_000_000, 'Nyaa', 15, 0, P(1, 1, 0, 'ignore', ['title_related_series'], 0, 0, 0, false)),
    ],
    seriesId: d.series.kaguya,
  }
}
export const RELEASE_SEARCH = [{ match: /^\/api\/v1\/release\?/, respond: (d) => releases(d) }]

function compareSnapshot(d) {
  const F = d.series.frieren
  const ch = d.chapters.reader
  const pg = (i, w) => ({ url: `/api/v1/reader/chapter/${ch}/page/${i}`, width: w, height: Math.round(w * 1.5), bytes: 380_000 + i * 20_000 })
  const q = (tier, score, isUpgrade, w, rp, cp, bpp) => ({
    tier,
    score,
    matchedFormats: [],
    isUpgrade,
    reason: null,
    medianWidth: w,
    pageCount: 18,
    currentTier: 'aggregator',
    currentScore: 31,
    currentWidth: 800,
    resolutionPoints: rp,
    compressionPoints: cp,
    bitsPerPixel: bpp,
    currentResolutionPoints: 20,
    currentCompressionPoints: 11,
    currentBitsPerPixel: 0.8,
  })
  const panel = (mappingId, sourceName, displayName, w, quality, pages) => ({
    mappingId,
    sourceName,
    displayName,
    status: 'ready',
    error: null,
    chapterLabel: 'Ch. 63',
    aligned: true,
    pages,
    pageCount: 18,
    quality,
  })
  return {
    seriesId: F,
    running: false,
    mixedChapters: false,
    pagesAligned: true,
    chapterNumber: 63,
    commonChapters: [61, 62, 63],
    panels: [
      panel(1, 'mangadex', 'MangaDex', 1600, q('scanlator', 94, true, 1600, 60, 34, 1.8), [pg(1, 1600), pg(2, 1600), pg(3, 1600)]),
      panel(2, 'weebcentral', 'Weeb Central', 1100, q('aggregator', 58, true, 1100, 38, 20, 1.2), [pg(1, 1100), pg(2, 1100), pg(3, 1100)]),
      panel(3, 'atsumaru', 'Atsumaru', 800, q('aggregator', 30, false, 800, 20, 10, 0.8), [pg(1, 800), null, pg(3, 800)]),
    ],
  }
}
export const COMPARE = [
  { method: 'POST', match: /^\/api\/v1\/sourcemapping\/compare$/, respond: (d) => compareSnapshot(d) },
  { match: /^\/api\/v1\/sourcemapping\/compare\?/, respond: (d) => compareSnapshot(d) },
]

// The Link a source search asks the site itself, so it is answered here instead.
export const SOURCE_SEARCH = [
  {
    match: /^\/api\/v1\/search\/source\?/,
    respond: (d) => {
      const cover = `/api/v1/mediacover/${d.series.frieren}/cover.jpg`
      const r = (id, title, description) => ({ sourceSeriesId: id, title, url: `https://example.org/series/${id}`, coverUrl: cover, description })
      return [
        r('frieren-beyond-journeys-end', "Frieren: Beyond Journey's End", 'The adventure is over but life goes on for an elf mage just beginning to learn what living is all about.'),
        r('sousou-no-frieren', 'Sousou no Frieren', 'Raw chapters of Frieren at the Funeral.'),
        r('frieren-official-guidebook', "Frieren: Beyond Journey's End Official Guidebook", null),
      ]
    },
  },
]

// The showcase's tracker tokens are placeholders and MyAnimeList's never connected, and its sync
// interval was set to an hour to keep runs quiet. Show every tracker connected, on the default 30.
export const TRACKERS = [
  {
    match: /^\/api\/v1\/scrobble\/status$/,
    apply: (b) => ({
      ...b,
      ...(b.intervalMinutes !== undefined ? { intervalMinutes: 30 } : {}),
      connections: (b.connections ?? []).map((c) =>
        ['anilist', 'mal', 'kitsu', 'mangabaka'].includes(c.service) ? { ...c, configured: true, connected: true, username: c.username ?? 'maki_reads' } : c,
      ),
    }),
  },
  { match: /^\/api\/v1\/settings\/scrobble$/, apply: (b) => ({ ...b, intervalMinutes: 30 }) },
]

// ---- Reader ----

export const NOTES = [
  {
    match: /^\/api\/v1\/chapters\/\d+\/notes$/,
    respond: (d) => {
      const chapterId = Number(d.url.pathname.match(/chapters\/(\d+)/)[1])
      const note = (id, extra) => ({ id, chapterId, parentId: null, editedAt: null, deleted: null, ...extra })
      return [
        note(101, {
          pageIndex: 0,
          visibility: 'shared',
          body: 'The opening panel mirrors the last page of chapter 1. Same field, fifty years later.',
          author: ME,
          isMine: true,
          canEdit: true,
          canDelete: true,
          createdAt: ago(26 * 60),
          replies: [
            note(102, { parentId: 101, pageIndex: null, visibility: 'shared', body: 'Noticed that too. Those are the flowers Himmel picked.', author: RIN, isMine: false, canEdit: false, canDelete: false, createdAt: ago(20 * 60) }),
          ],
        }),
        note(103, { pageIndex: 0, visibility: 'private', body: 'Reread this before the next anime episode.', author: ME, isMine: true, canEdit: true, canDelete: true, createdAt: ago(300) }),
        note(104, {
          pageIndex: 0,
          visibility: 'shared',
          body: "Watch Fern's hands here. ||She already knows Frieren is holding back her mana.||",
          author: RIN,
          isMine: false,
          canEdit: false,
          canDelete: false,
          createdAt: ago(90),
          replies: [],
        }),
      ]
    },
  },
  { match: /^\/api\/v1\/reader\/chapter\/\d+$/, apply: (b) => ({ ...b, noteCount: 3, notedPages: [0] }) },
]

// ---- Discover ----

export const HIDDEN_EVERYWHERE = [
  {
    match: /^\/api\/v1\/recommendations\/discover\/hidden$/,
    respond: () => ({ terms: [{ kind: 'genre', name: 'Horror' }, { kind: 'genre', name: 'Ecchi' }, { kind: 'tag', name: 'Gore' }] }),
  },
]

// Real catalogue entries, so the cards carry their own covers.
const SHORTLISTED = [
  { id: 222, savedFrom: 'rail:trending', days: 70, statusChange: { from: 'Ongoing', to: 'Hiatus' }, newChapters: 12 },
  { id: 2238, note: 'Recommended by a friend. The art school arc is the best part.', savedFrom: 'creator', savedFromDetail: 'Tsubasa Yamaguchi', days: 200 },
  { id: 3347, savedFrom: 'search', days: 20 },
  { id: 6886, savedFrom: 'importlist', savedFromDetail: 'AniList', days: 5, newChapters: 3 },
]

async function shortlist(d) {
  const entries = []
  for (const s of SHORTLISTED) {
    // A title the content rating hides answers 403; leave it out rather than fail the shot.
    const detail = await d.api(`/recommendations/detail/${s.id}`).catch(() => null)
    if (!detail) continue
    const item = {
      providerId: String(s.id),
      title: detail.title,
      coverUrl: detail.coverUrl ?? null,
      thumbUrl: detail.thumbUrl ?? detail.coverUrl ?? null,
      thumbUrlHiDpi: detail.thumbUrlHiDpi ?? null,
      year: detail.year ?? null,
      description: detail.description ?? null,
      status: detail.status ?? null,
      rating: detail.rating ?? null,
      totalChapters: detail.totalChapters ?? null,
      matchedGenres: (detail.genres ?? []).slice(0, 2),
      matchedTags: [],
      authorMatch: false,
      relationKind: null,
      relatedToTitle: null,
      becauseOfTitle: null,
    }
    entries.push({
      mangaBakaId: s.id,
      title: detail.title,
      item,
      type: 'manga',
      hasAnime: false,
      note: s.note ?? null,
      savedFrom: s.savedFrom,
      savedFromDetail: s.savedFromDetail ?? null,
      createdAtUtc: ago(s.days * DAY),
      statusChange: s.statusChange ?? null,
      newChapters: s.newChapters ?? null,
      library: null,
    })
  }
  return { catalogueAvailable: true, entries }
}
export const SHORTLIST = [
  { match: /^\/api\/v1\/shortlist$/, respond: (d) => shortlist(d) },
  { match: /^\/api\/v1\/shortlist\/ids$/, respond: () => ({ ids: SHORTLISTED.map((s) => s.id), count: SHORTLISTED.length }) },
]

// ---- Settings ----

export const API_KEYS = [
  {
    match: /^\/api\/v1\/account\/apikeys$/,
    respond: () => [
      { id: 1, name: 'Reading app', prefix: 'mk_a1b2', scope: 'Opds', createdAt: ago(60 * DAY), lastUsedAt: ago(120), revokedAt: null },
      { id: 2, name: 'Home automation', prefix: 'mk_c3d4', scope: 'Full', createdAt: ago(20 * DAY), lastUsedAt: null, revokedAt: null },
      { id: 3, name: 'Old laptop', prefix: 'mk_e5f6', scope: 'Full', createdAt: ago(300 * DAY), lastUsedAt: ago(120 * DAY), revokedAt: ago(100 * DAY) },
    ],
  },
]

const RELEASE_NOTES = "## What's new\n\n- Offline reading keeps your place\n- Faster library imports\n\n## Fixes\n\n- The reader no longer jumps on rotate"
// The minor release after the one the app shows, so the card never offers an older version.
const nextMinor = (version) => version.replace(/^(\d+)\.(\d+)\..*$/, (_, major, minor) => `${major}.${Number(minor) + 1}.0`)
const shownVersion = (d) => (d.version ?? 'v0.37.0').replace(/^v/, '')
const update = (d, extra) => ({
  currentVersion: shownVersion(d),
  isDevBuild: false,
  isDocker: false,
  updateAvailable: true,
  latestVersion: nextMinor(shownVersion(d)),
  releaseUrl: 'https://github.com/OrbitMPGH/Maki/releases',
  releaseNotes: RELEASE_NOTES,
  checkedAt: ago(45),
  runtime: 'desktop',
  updateReady: true,
  ...extra,
})
export const UPDATE_DESKTOP = [{ match: /^\/api\/v1\/system\/update$/, respond: (d) => update(d, {}) }]
export const UPDATE_DOCKER = [{ match: /^\/api\/v1\/system\/update$/, respond: (d) => update(d, { isDocker: true, runtime: 'docker', updateReady: false }) }]

const OPDS_ON = { enabled: true, trackProgress: true, hasToken: true, tokenPrefix: 'f07be2', feedUrl: '/api/v1/opds/f07be2c19a44d85e7a30', komga: true }
export const OPDS = [{ match: /^\/api\/v1\/settings\/opds$/, apply: (b) => ({ ...b, ...OPDS_ON }) }]

export const SOURCE_PROXY = [
  { match: /^\/api\/v1\/settings\/source-proxy$/, respond: () => ({ url: 'http://192.168.1.20:3128', sources: ['mangadex', 'mangapill'] }) },
  { match: /^\/api\/v1\/settings\/connection-tests$/, apply: (b) => [...(Array.isArray(b) ? b.filter((t) => t.key !== 'sourceproxy') : []), { key: 'sourceproxy', ok: true, message: null, testedAt: ago(12) }] },
]

export const KAVITA_SYNC = [{ match: /^\/api\/v1\/reader\/used$/, apply: (b) => ({ ...b, used: true, kavita: true }) }]

export const KAVITA = [
  {
    match: /^\/api\/v1\/settings\/kavita$/,
    apply: (b) => ({ ...b, url: 'http://192.168.1.20:5000', apiKey: 'kavita-example-key', pathMapFrom: '/data/manga', pathMapTo: '/manga', userId: 1, resolvedUserId: 1 }),
  },
  { match: /^\/api\/v1\/settings\/connection-tests$/, apply: (b) => [...(Array.isArray(b) ? b.filter((t) => t.key !== 'kavita') : []), { key: 'kavita', ok: true, message: null, testedAt: ago(12) }] },
  { match: /^\/api\/v1\/settings\/kavita\/libraries$/, respond: () => [{ id: 1, name: 'Manga' }, { id: 2, name: 'Webtoons' }] },
  { match: /^\/api\/v1\/settings\/scrobble$/, apply: (b) => ({ ...b, libraryIds: '1' }) },
]

export const PAGE_CONVERSION_RUNNING = [
  {
    match: /^\/api\/v1\/pageconversion$/,
    apply: (b) => ({
      ...b,
      settings: { ...(b.settings ?? {}), format: 'webp', stop: 'balanced', pngLossless: true },
      pass: {
        state: 'running',
        hold: null,
        currentFile: 'ONE PIECE (1997)/ONE PIECE Ch.12.cbz',
        totals: { startedAtUtc: ago(40), finishedAtUtc: null, converted: 118, unchanged: 9, hardlinked: 0, failed: 0, savedBytes: 1_717_986_918 },
      },
      library: { ...(b.library ?? {}), convertedFiles: 530, savedBytes: 11_811_160_064, pendingFiles: 1290, queuedFiles: 6, trashBytes: 6_549_825_126, trashFiles: 118, trashDays: 14 },
    }),
  },
]

export const RECYCLE_BIN = [
  {
    match: /^\/api\/v1\/recyclebin$/,
    respond: (d) => {
      const F = d.series.frieren
      const K = d.series.kaguya
      const O = d.series.onePiece
      const e = (id, sid, title, folder, file, size, reason, daysAgo, by, chapters) => ({
        id,
        seriesId: sid,
        seriesTitle: title,
        seriesExists: true,
        fileName: file,
        relativePath: `${folder}/${file}`,
        size,
        reason,
        deletedAt: ago(daysAgo * DAY),
        deletedBy: by,
        expiresAt: ago(-(14 - daysAgo) * DAY),
        missing: false,
        chapters,
      })
      const fr = "Frieren: Beyond Journey's End"
      const frDir = "Frieren Beyond Journey's End (2020)"
      return {
        retentionDays: 14,
        totalBytes: 262_500_000,
        entries: [
          e(1, F, fr, frDir, "Frieren Beyond Journey's End Ch.18.cbz", 31_000_000, 'readCleanup', 2, null, [{ number: 18, volume: null, language: 'en' }]),
          e(2, F, fr, frDir, "Frieren Beyond Journey's End Ch.19.cbz", 29_500_000, 'readCleanup', 2, null, [{ number: 19, volume: null, language: 'en' }]),
          e(3, K, 'Kaguya-sama: Love is War', 'Kaguya-sama Love is War (2016)', 'Kaguya-sama Love is War Vol.03.cbz', 142_000_000, 'removeChapter', 5, 'Maki', [
            { number: 21, volume: 3, language: 'en' },
            { number: 22, volume: 3, language: 'en' },
          ]),
          e(4, O, 'ONE PIECE', 'ONE PIECE (1997)', 'ONE PIECE Ch.12.cbz', 22_000_000, 'deleteFile', 10, 'Maki', [{ number: 12, volume: null, language: 'en' }]),
        ],
      }
    },
  },
  { match: /^\/api\/v1\/recyclebin\/retention$/, respond: () => ({ days: 14 }) },
]

export const TWO_FACTOR = [
  { match: /^\/api\/v1\/account\/2fa$/, respond: () => ({ enabled: false, hasAuthenticator: false, recoveryCodesLeft: 0, available: true, hasPassword: true, ssoDelegated: false }) },
  { method: 'POST', match: /^\/api\/v1\/account\/2fa\/setup$/, respond: () => ({ sharedKey: 'JBSW Y3DP EHPK 3PXP', authenticatorUri: 'otpauth://totp/Maki:maki?secret=JBSWY3DPEHPK3PXP&issuer=Maki' }) },
]

// ---- First run ----

export const SETUP_GUIDE = [{ match: /^\/api\/v1\/settings\/setup$/, apply: (b) => ({ ...b, completed: false }) }]

export const METADATA_GATE = [
  { match: /^\/api\/v1\/settings\/metadata$/, apply: (b) => ({ ...b, dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false }) },
  {
    match: /^\/api\/v1\/settings\/metadata\/dump-progress$/,
    respond: () => ({
      running: true,
      phase: 'downloading',
      downloadedBytes: 1_153_433_600,
      totalBytes: 1_887_436_800,
      indexProgress: null,
      bytesPerSecond: 14_680_064,
      estimatedSecondsRemaining: 50,
      startedAt: ago(2),
      finishedAt: null,
      lastInstalled: false,
      lastError: null,
    }),
  },
]

export const FIRST_ACCOUNT = [{ match: /^\/initialize\.json$/, apply: (b) => ({ ...b, setupNeeded: true }) }]

// ---- Import ----

const hit = (id, title, year, status, ch) => ({ providerId: id, title, coverUrl: null, year, status, description: null, totalChapters: ch })
function scanCandidates(d) {
  const cand = (folderName, cleanedTitle, n, rec, matches, existingSeriesId = null, kind = 'new', extra = {}) => ({
    folderName,
    cleanedTitle,
    comicCount: n,
    recognizedCount: rec,
    matches,
    existingSeriesId,
    kind,
    matchSource: matches.length ? 'folder' : null,
    matchHint: null,
    ...extra,
  })
  return [
    cand('Blue Period (2017) [Digital]', 'Blue Period', 60, 60, [hit('2238', 'Blue Period', 2017, 'Ongoing', 160)]),
    cand('March Comes in Like a Lion v01-17', 'March Comes in Like a Lion', 17, 17, [hit('3347', 'March Comes in Like a Lion', 2007, 'Ongoing', 200)], null, 'new', { matchSource: 'comicInfo', matchHint: '3-gatsu no Lion' }),
    cand('Skip and Loafer [Seven Seas]', 'Skip and Loafer', 10, 10, [hit('86', 'Skip and Loafer', 2018, 'Ongoing', 70)]),
    cand('mushishi', 'mushishi', 10, 10, [hit('13246', 'Mushishi', 1999, 'Completed', 50)]),
    cand('Look Back (2021)', 'Look Back', 1, 1, [hit('9465', 'Look Back', 2021, 'Completed', 1)]),
    cand('Blue Giant v01-10', 'Blue Giant', 10, 10, [hit('2447', 'Blue Giant', 2013, 'Completed', 80)]),
    cand('Insomniacs After School', 'Insomniacs After School', 0, 0, [hit('5201', 'Insomniacs After School', 2019, 'Completed', 123)]),
    cand('apothecary diaries', 'apothecary diaries', 40, 38, [hit('222', 'The Apothecary Diaries', 2017, 'Ongoing', 80), hit('84242', 'The Apothecary Diaries (Novel)', 2011, 'Ongoing', 15)]),
    cand('Delicious in Dungeon [Yen Press]', 'Delicious in Dungeon', 97, 97, [hit('6886', 'Delicious in Dungeon', 2014, 'Completed', 97)]),
    cand('Kaguya-sama Love is War', 'Kaguya-sama Love is War', 28, 28, [hit('10236', 'Kaguya-sama: Love is War', 2015, 'Completed', 281)], d.series.kaguya, 'inLibrary', { matchSource: 'library' }),
    cand('ONE PIECE', 'ONE PIECE', 105, 105, [hit('10237', 'ONE PIECE', 1997, 'Ongoing', 1130)], d.series.onePiece, 'inLibrary', { matchSource: 'library' }),
    cand('zz_unsorted_scans_2019', 'zz unsorted scans 2019', 3, 0, []),
    cand('Misc oneshots', 'Misc oneshots', 5, 1, []),
  ]
}

function importPlans() {
  const f = (name, source, kind, action, size, number, extra = {}) => ({
    name,
    source,
    entry: null,
    kind,
    action,
    aside: null,
    size,
    number,
    volume: null,
    volumeEnd: null,
    chapters: null,
    unlinked: null,
    loneFile: false,
    ...extra,
  })
  const plan = (folderName, seriesTitle, folderAction, target, files, extra = {}) => ({
    folderName,
    error: null,
    seriesTitle,
    existingSeriesId: null,
    folderAction,
    targetFolderName: target,
    seriesFolderName: target,
    linkDeferred: true,
    writesCover: true,
    kind: 'new',
    skipped: null,
    files,
    ...extra,
  })
  return [
    plan('Blue Period (2017) [Digital]', 'Blue Period', 'rename', 'Blue Period (2017)', [
      f('Blue Period Ch.1.cbz', 'Blue Period - c001.cbz', 'cbz', 'register', 24_000_000, '1'),
      f('Blue Period Ch.2.cbz', 'Blue Period - c002.zip', 'zip', 'build', 22_500_000, '2'),
    ]),
    plan('apothecary diaries', 'The Apothecary Diaries', 'rename', 'The Apothecary Diaries (2017)', [
      f('The Apothecary Diaries Ch.9.cbz', 'broken.cbz', 'cbz', 'rebuildInPlace', 19_000_000, '9', { aside: 'broken.cbz.bak', unlinked: 'noMatchingChapter' }),
    ], { skipped: [{ name: 'Thumbs.db.cbz', reason: 'unreadable' }, { name: 'Ch 003 (copy).cbz', reason: 'duplicate' }] }),
    plan('Delicious in Dungeon [Yen Press]', 'Delicious in Dungeon', 'keep', 'Delicious in Dungeon [Yen Press]', [
      f('Delicious in Dungeon Vol.1.cbz', 'Vol 1.cbz', 'cbz', 'register', 180_000_000, null, { volume: 1, volumeEnd: 1 }),
    ]),
    plan('March Comes in Like a Lion v01-17', 'March Comes in Like a Lion', 'rename', 'March Comes in Like a Lion (2007)', [
      f('March Comes in Like a Lion Vol.1.cbz', '3-gatsu no Lion v01.cbz', 'cbz', 'register', 160_000_000, null, { volume: 1, volumeEnd: 1 }),
    ]),
    plan('Skip and Loafer [Seven Seas]', 'Skip and Loafer', 'rename', 'Skip and Loafer (2018)', [f('Skip and Loafer Vol.1.cbz', 'Skip and Loafer v01.cbz', 'cbz', 'register', 150_000_000, null, { volume: 1, volumeEnd: 1 })]),
    plan('mushishi', 'Mushishi', 'rename', 'Mushishi (1999)', [f('Mushishi Vol.1.cbz', 'mushishi_01.cbz', 'cbz', 'register', 140_000_000, null, { volume: 1, volumeEnd: 1 })]),
    plan('Look Back (2021)', 'Look Back', 'keep', 'Look Back (2021)', [f('Look Back Ch.1.cbz', 'Look Back.cbz', 'cbz', 'register', 90_000_000, '1', { loneFile: true })]),
    plan('Blue Giant v01-10', 'Blue Giant', 'rename', 'Blue Giant (2013)', [f('Blue Giant Vol.1.cbz', 'Blue Giant v01.cbz', 'cbz', 'register', 170_000_000, null, { volume: 1, volumeEnd: 1 })]),
    plan('Insomniacs After School', null, 'keep', null, null, { error: 'The folder holds no readable comic files.', linkDeferred: false, writesCover: false }),
  ]
}

function importBatches(d) {
  const bf = (id, orig, folderName, sid, seriesTitle, createdSeries, folderAction, fileCount, extra = {}) => ({
    id,
    originalFolderName: orig,
    folderName,
    seriesId: sid,
    seriesTitle,
    createdSeries,
    folderAction,
    fileCount,
    builtCount: 0,
    undoneAt: null,
    linkPending: false,
    seriesGone: false,
    diskPending: false,
    ...extra,
  })
  return [
    {
      batchId: 'b-recent',
      rootFolderId: 1,
      createdAt: ago(300),
      folders: [
        bf(11, 'Frieren (2020) [Digital]', "Frieren Beyond Journey's End (2020)", d.series.frieren, "Frieren: Beyond Journey's End", true, 'rename', 62, { builtCount: 3 }),
        bf(12, 'kaguya-sama extras', 'Kaguya-sama Love is War (2016)', d.series.kaguya, 'Kaguya-sama: Love is War', false, 'merge', 6),
      ],
    },
    {
      batchId: 'b-older',
      rootFolderId: 1,
      createdAt: ago(7 * DAY),
      folders: [bf(13, 'ONE PIECE [Retail]', 'ONE PIECE (1997)', d.series.onePiece, 'ONE PIECE', true, 'rename', 17, { undoneAt: ago(6 * DAY) })],
    },
  ]
}

export const IMPORT = [
  { match: /^\/api\/v1\/libraryimport\/scan\?/, respond: (d) => scanCandidates(d) },
  { method: 'POST', match: /^\/api\/v1\/libraryimport\/plan$/, respond: () => importPlans() },
  { match: /^\/api\/v1\/libraryimport\/batches/, respond: (d) => importBatches(d) },
]

function mihon(d) {
  const m = (index, title, author, extra = {}) => ({
    index,
    title,
    author,
    categories: ['Reading'],
    aniListId: null,
    malId: null,
    kitsuId: null,
    mangaBakaId: null,
    readNumbers: [],
    trackerLastRead: null,
    chapterCount: 0,
    readCount: 0,
    ...extra,
  })
  const upTo = (n) => Array.from({ length: n }, (_, i) => i + 1)
  return {
    parse: {
      skippedNonLibrary: 4,
      categoryCount: 3,
      manga: [
        m(0, 'Sousou no Frieren', 'Yamada Kanehito', { aniListId: 118586, readNumbers: upTo(25), chapterCount: 147, readCount: 25 }),
        m(1, 'Kaguya-sama wa Kokurasetai', 'Akasaka Aka', { malId: 90125, categories: ['Finished'], readNumbers: upTo(281), chapterCount: 281, readCount: 281 }),
        m(2, 'One Piece', 'Oda Eiichiro', { aniListId: 30013, chapterCount: 1130, readCount: 1100, readNumbers: upTo(1100) }),
        m(3, 'Blue Period', 'Yamaguchi Tsubasa', { mangaBakaId: '2238', chapterCount: 60, readCount: 40, readNumbers: upTo(40) }),
        m(4, 'Kusuriya no Hitorigoto', 'Natsu Hyuuga', { categories: [], chapterCount: 60, readCount: 12, readNumbers: upTo(12) }),
        m(5, 'Untitled Scan Group Oneshot', null, { categories: ['Plan to read'] }),
      ],
    },
    resolve: {
      results: [
        { index: 0, status: 'matched', matchedBy: 'anilist', match: hit('10101', "Frieren: Beyond Journey's End", 2020, 'Hiatus', 147), candidates: [], library: 'visible', seriesId: d.series.frieren },
        { index: 1, status: 'matched', matchedBy: 'mal', match: hit('10102', 'Kaguya-sama: Love is War', 2015, 'Completed', 281), candidates: [], library: 'visible', seriesId: d.series.kaguya },
        { index: 2, status: 'matched', matchedBy: 'anilist', match: hit('10103', 'ONE PIECE', 1997, 'Ongoing', 1130), candidates: [], library: 'visible', seriesId: d.series.onePiece },
        { index: 3, status: 'matched', matchedBy: 'mangabaka', match: hit('2238', 'Blue Period', 2017, 'Ongoing', 160), candidates: [], library: 'none', seriesId: null },
        {
          index: 4,
          status: 'needsReview',
          matchedBy: 'title',
          match: null,
          candidates: [hit('222', 'The Apothecary Diaries', 2017, 'Ongoing', 80), hit('84242', 'The Apothecary Diaries (Novel)', 2011, 'Ongoing', 15)],
          library: 'none',
          seriesId: null,
        },
        { index: 5, status: 'notFound', matchedBy: null, match: null, candidates: [], library: 'none', seriesId: null },
      ],
    },
  }
}

async function withCovers(d, resolve) {
  const cover = async (m, sid) => {
    if (!m) return m
    if (sid) return { ...m, coverUrl: `/api/v1/mediacover/${sid}/cover.jpg` }
    const detail = await d.api(`/recommendations/detail/${m.providerId}`).catch(() => null)
    return { ...m, coverUrl: detail?.coverUrl ?? null }
  }
  const results = []
  for (const r of resolve.results) {
    results.push({ ...r, match: await cover(r.match, r.seriesId), candidates: await Promise.all(r.candidates.map((c) => cover(c, null))) })
  }
  return { results }
}

export const MIHON = [
  { method: 'POST', match: /^\/api\/v1\/mihonimport\/parse$/, respond: (d) => mihon(d).parse },
  { method: 'POST', match: /^\/api\/v1\/mihonimport\/resolve$/, respond: (d) => withCovers(d, mihon(d).resolve) },
]

// ---- v0.39.0 ----

// Server upscaling on an Intel Arc A310 beside the CPU's integrated graphics. Nothing here measures,
// downloads a runtime or a model: setup's writes are answered from here.
const ARC = 'Intel(R) Arc(TM) A310 LP Graphics (dGPU)'
const UHD = 'Intel(R) UHD Graphics 770 (iGPU)'
const GPUS = [
  { kind: 'discrete', name: ARC, problem: null, pci: '0000:03:00.0' },
  { kind: 'integrated', name: UHD, problem: null, pci: '0000:00:02.0' },
]
const RUNTIME_INSTALLED = { state: 'installed', percent: null, version: '26.44.40734.8-igc2.43.9', source: 'download', bytes: 429_194_781, problem: null }
const SETUP_NONE = { state: 'none', device: null, engine: null, seconds: null, ratio: null, openVinoFailed: false, pending: false, gpuName: null, defaultModel: null, measure: null }
const engineWith = (extra) => ({ openVino: true, forced: null, gpus: GPUS, gpuRuntime: null, models: [], calibration: 'idle', platform: 'linux', ...extra })
const modelId = (catalog, re, fallback) => catalog.find((m) => re.test(m.id))?.id ?? fallback

// `run` is the id the wizard started its measure under; the answer has to carry it back.
function measured(run) {
  const step = (id, extra = {}) => ({ id, state: 'done', percent: null, seconds: null, bytes: null, detail: null, ...extra })
  return {
    id: run,
    device: 'gpu:discrete',
    state: 'done',
    steps: [step('runtime', { detail: 'installed', bytes: 429_194_781 }), step('test'), step('compare'), step('time', { seconds: 0.31 })],
    failedStep: null,
    problem: null,
    result: { device: 'gpu:discrete', engine: null, seconds: 0.31, ratio: null, openVinoFailed: false, pending: false, gpuName: ARC },
  }
}
const beforeSetup = (b, d) => ({
  ...b,
  settings: { ...b.settings, enabled: false, device: 'auto' },
  catalog: (b.catalog ?? []).map((m) => (m.bundled ? m : { ...m, status: 'missing', error: null })),
  cache: { bytes: 0, files: 0 },
  queue: { pending: 0, working: 0 },
  engine: engineWith({ gpuRuntime: { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null } }),
  setup: { ...SETUP_NONE, measure: d.state.upscaleRun ? measured(d.state.upscaleRun) : null },
})

export const UPSCALING_SETUP = [
  {
    match: /^\/api\/v1\/upscaling$/,
    apply: beforeSetup,
  },
  {
    method: 'POST',
    match: /^\/api\/v1\/upscaling\/setup\/measure$/,
    respond: async (d) => {
      d.state.upscaleRun = d.body?.runId ?? 'docshots'
      return beforeSetup(await d.api('/upscaling'), d)
    },
  },
  { method: 'POST', match: /^\/api\/v1\/upscaling\/setup\/rescan$/, respond: async (d) => beforeSetup(await d.api('/upscaling'), d) },
]

export const UPSCALING_DONE = [
  {
    match: /^\/api\/v1\/upscaling$/,
    apply: (b) => {
      const catalog = b.catalog ?? []
      const maki = modelId(catalog, /^maki-2x$/, 'maki-2x')
      const pro = modelId(catalog, /^maki-2x-pro$/, 'maki-2x-pro')
      const onGpu = (model) => ({ model, engine: 'openvino-gpu', device: ARC, streams: null, pinned: null, measured: null })
      return {
        ...b,
        settings: { ...b.settings, enabled: true, models: [maki, pro], device: 'gpu:discrete', cpuEngine: 'auto' },
        catalog: catalog.map((m) => ([maki, pro].includes(m.id) ? { ...m, status: 'ready', error: null } : m)),
        cache: { bytes: 851_443_712, files: 784 },
        queue: { pending: 0, working: 0 },
        engine: engineWith({ gpuRuntime: RUNTIME_INSTALLED, models: [onGpu(maki), onGpu(pro)] }),
        setup: { ...SETUP_NONE, state: 'done', device: 'gpu:discrete', seconds: 0.31, gpuName: ARC, defaultModel: pro },
      }
    },
  },
]

// Watermark removal on, with the scan partway through the library.
export const WATERMARKS = [
  {
    match: /^\/api\/v1\/settings\/watermarks$/,
    respond: () => ({
      enabled: true,
      series: 6,
      files: 412,
      searched: 1286,
      total: 2140,
      working: { series: 'Kaguya-sama: Love is War', file: 37, files: 112, holding: false },
      idle: false,
    }),
  },
  {
    match: /^\/api\/v1\/health\/running$/,
    apply: (b) => ({
      ...b,
      process: { ...(b.process ?? {}), cpuPercent: 7 },
      items: [
        { kind: 'watermarkScan', done: 1286, total: 2140, detail: 'Kaguya-sama: Love is War', phase: 'searching', startedAtUtc: ago(26), control: null },
        ...(b.items ?? []).filter((i) => i.kind !== 'watermarkScan'),
      ],
    }),
  },
]

// Two system checks that fail, since the showcase has nothing wrong with it.
const FAILING_CHECKS = {
  FlareSolverr: { status: 'error', message: 'FlareSolverr: connection failed' },
  'disk:/config': { status: 'warning', message: '/config: 9.2 GiB free (4%)' },
}
const failChecks = (v) =>
  Array.isArray(v)
    ? v.map(failChecks)
    : v && typeof v === 'object'
      ? { ...Object.fromEntries(Object.entries(v).map(([k, x]) => [k, failChecks(x)])), ...(v.category && FAILING_CHECKS[v.id] && { ...FAILING_CHECKS[v.id], checkedAt: ago(3) }) }
      : v
export const CHECKS_FAILING = [{ match: /^\/api\/v1\/health(\/(checks|overview))?$/, apply: failChecks }]

// The log viewer: a quiet morning on a home server.
function logLines(version) {
  const lines = [
    [330, 'INF', 'Startup', `Maki ${version} started on port 8990 (Docker, linux-x64)`],
    [329.5, 'INF', 'Database', 'Migrations are up to date'],
    [329, 'INF', 'MetadataDump', 'Catalogue snapshot is current (refreshed 2 days ago)'],
    [328, 'INF', 'CatalogueIndexCache', 'Loaded the catalogue indexes from their snapshot in 0.30s'],
    [300, 'INF', 'RefreshSeriesJob', 'Refreshed 42 series in 18.4s: 6 new chapters'],
    [299, 'INF', 'MonitorService', "Frieren: Beyond Journey's End: 1 wanted chapter queued from MangaDex"],
    [298, 'INF', 'DownloadWorker', "Frieren: Beyond Journey's End Ch. 64 downloaded from MangaDex (18 pages, 6.1 MB)"],
    [240, 'INF', 'UpscaleCalibration', 'Maki 2x on the GPU: 0.31 s a page on Intel Arc A310 LP'],
    [180, 'WRN', 'SourceClient', 'weebcentral answered 429 Too Many Requests, retrying in 30 s'],
    [179, 'INF', 'SourceClient', 'weebcentral answered after a retry'],
    [120, 'INF', 'Http', 'GET /api/v1/series responded 200 in 38 ms'],
    [110, 'INF', 'ImportListJob', 'AniList list synced: 3 new series to review'],
    [100, 'INF', 'RefreshSeriesJob', 'Refreshed 42 series in 16.9s: 2 new chapters'],
    [95, 'ERR', 'ScrobbleService', 'AniList sync failed for 1 series, trying again at the next sync', 'System.Net.Http.HttpRequestException: Response status code does not indicate success: 502 (Bad Gateway).\n   at System.Net.Http.HttpResponseMessage.EnsureSuccessStatusCode()\n   at Maki.Api.Scrobbling.AniListClient.SaveProgressAsync(Int32 mediaId, Int32 progress, CancellationToken ct)\n   at Maki.Api.Scrobbling.ScrobbleService.SyncSeriesAsync(Series series, CancellationToken ct)'],
    [60, 'INF', 'HealthMonitor', 'Health check finished: 14 passed, 0 warnings'],
    [32, 'INF', 'BackupJob', 'Backup written (12.4 MB), keeping the last 7'],
    [12, 'INF', 'Http', 'GET /api/v1/reader/chapter/2210 responded 200 in 21 ms'],
    [11, 'INF', 'ReaderService', "Maki finished Frieren: Beyond Journey's End Ch. 63"],
    [10, 'INF', 'UpscaleWorker', "Upscaled 18 pages of Frieren: Beyond Journey's End Ch. 64 on Intel Arc A310 LP in 5.6s"],
    [8, 'INF', 'SmartDownload', "Frieren: Beyond Journey's End: 2 chapters ahead of the reader queued"],
    [7, 'INF', 'DownloadWorker', "Frieren: Beyond Journey's End Ch. 65 downloaded from MangaDex (19 pages, 6.4 MB)"],
    [6, 'INF', 'DownloadBatchNotifier', "Frieren: Beyond Journey's End: 20 chapters ready to read (stacked 3)"],
    [5, 'WRN', 'Http', 'GET /api/v1/recommendations/discover/genres responded 200 in 1709 ms'],
    [4, 'INF', 'DiscoverService', 'Computed 19 Discover genre rails in 1.7s'],
    [2, 'INF', 'WatermarkScanWorker', 'Kaguya-sama: Love is War: file 37 of 112 searched'],
  ]
  return lines.map(([min, level, component, message, exception], i) => ({ id: i + 1, time: ago(min), level, component, message, exception: exception ?? null }))
}
export const LOGS = [
  { match: /^\/api\/v1\/logs\/settings$/, apply: (b) => ({ ...b, logDir: '/config/logs' }) },
  {
    match: /^\/api\/v1\/logs\/live/,
    respond: (d) => {
      const all = logLines(shownVersion(d))
      const after = Number(d.url.searchParams.get('after') ?? 0)
      const entries = after > 0 ? [] : all
      return { entries, latestId: all.length, total: entries.length, components: [...new Set(all.map((e) => e.component))].sort(), runId: 'docshots', truncated: false }
    },
  },
  {
    match: /^\/api\/v1\/logs\/files$/,
    respond: () => [
      { name: 'maki-20261203.log', size: 1_843_200, modified: ago(2), main: true },
      { name: 'maki-20261202.log', size: 4_620_288, modified: ago(DAY), main: false },
      { name: 'maki-20261201.log', size: 3_981_312, modified: ago(2 * DAY), main: false },
    ],
  },
]

// Continuous with Fit width, a column cap and Adaptive scrolling on.
export const READER_CONTINUOUS = [
  { match: /^\/api\/v1\/reader\/chapter\/\d+$/, apply: (b) => ({ ...b, prefs: { ...(b.prefs ?? {}), mode: 'vertical', fit: 'width', maxWidth: 900, adaptiveScroll: true } }) },
]

// The series' groups as MangaDex would list them, without asking MangaDex.
export const SCANLATION_GROUPS = [
  {
    match: /^\/api\/v1\/scanlationgroups\/series\/\d+$/,
    respond: () => ({
      preferred: [],
      blocked: ['Fast Raws MTL'],
      global: { preferred: [], blocked: [] },
      seen: [
        { name: 'Frieren Fan Translations', chapters: 118 },
        { name: 'Elf Ear Scans', chapters: 31 },
        { name: 'Frieren Fan Translations, Elf Ear Scans', chapters: 4 },
        { name: 'Fast Raws MTL', chapters: 22, machineTranslation: true },
      ],
      sources: ['mangadex'],
      unreachable: [],
      taken: {
        groups: [
          { name: 'Frieren Fan Translations', chapters: 112, preferred: false, mainGroup: true, machineTranslation: false },
          { name: 'Elf Ear Scans', chapters: 9, preferred: false, mainGroup: false, machineTranslation: false },
          { name: 'Frieren Fan Translations, Elf Ear Scans', chapters: 4, preferred: false, mainGroup: true, machineTranslation: false },
        ],
        kept: 3,
        incomplete: 2,
        machine: 6,
      },
    }),
  },
]

// The series on Manual priority, so its Sources table has the drag handles.
export const SOURCE_ORDER_MANUAL = [
  { match: /^\/api\/v1\/sourcemapping\/quality\?seriesId=/, apply: (b) => ({ ...b, seriesMode: 'manual', mode: 'manual' }) },
]

export const UPGRADES_UNREAD_ONLY = [{ match: /^\/api\/v1\/settings\/upgrades$/, apply: (b) => ({ ...b, enabled: true, unreadOnly: true }) }]

// Smart Download's downloads for one series stacked in a single unread notification.
function stacked(d) {
  const F = d.series.frieren
  return {
    id: 990001,
    type: 'chapterDownloaded',
    level: 'info',
    title: "Frieren: Beyond Journey's End",
    body: '20 chapters ready to read',
    seriesId: F,
    chapterId: null,
    url: `/series/${F}`,
    coverUrl: `/api/v1/mediacover/${F}/cover.jpg`,
    createdAt: ago(6),
    read: false,
    badge: null,
    repeatCount: 3,
  }
}
export const STACKED_NOTIFICATION = [
  { match: /^\/api\/v1\/inbox(\?|$)/, apply: (b, d) => (d.url.searchParams.get('before') ? b : { ...b, items: [stacked(d), ...(b.items ?? [])], unread: (b.unread ?? 0) + 1 }) },
  { match: /^\/api\/v1\/inbox\/unread-count$/, apply: (b) => ({ ...b, count: (b.count ?? 0) + 1 }) },
]

// ---- v0.42.0 ----

// The search for new sources is off in the showcase, so a run never asks a real site for anything.
export const DOWNLOAD_SETTINGS = [{ match: /^\/api\/v1\/settings\/download$/, apply: (b) => ({ ...b, sourceDiscovery: true }) }]

export const DISCOVERY_NOTICE = [
  { match: /^\/api\/v1\/settings\/announcements$/, apply: (b) => ({ ...b, language: false, appearance: false, sourceDiscovery: true }) },
]

const MADOKAMI_MAPPING = 990042
const madokamiOn = (b) => b.map((s) => (s.name === 'madokami' ? { ...s, enabled: true } : s))
const foundLater = (b) => b.map((m) => (m.sourceName === 'atsumaru' ? { ...m, discoveredAt: ago(3 * DAY) } : m))
const MAPPINGS = /^\/api\/v1\/sourcemapping\?seriesId=/

// Atsumaru as a source the background search linked after the series was added.
export const FOUND_LATER = [{ match: MAPPINGS, apply: foundLater }]

// Frieren linked to Madokami as well: 14 English volumes, the first two already imported.
const VOLUME_CHAPTERS = [7, 17, 27, 37, 47, 57, 67, 77, 87, 97, 107, 117, 127, 137]
function madokamiVolumes() {
  const upload = [640, 640, 600, 560, 520, 470, 430, 390, 340, 300, 250, 190, 120, 40]
  return VOLUME_CHAPTERS.map((last, i) => {
    const v = i + 1
    const first = i === 0 ? 1 : VOLUME_CHAPTERS[i - 1] + 1
    return {
      guid: `madokami-${v}`,
      mappingId: MADOKAMI_MAPPING,
      title: `Frieren - Beyond Journey's End v${String(v).padStart(2, '0')} (Digital).cbz`,
      size: 168_000_000 + ((v * 37) % 11) * 6_400_000,
      uploadedAt: ago(upload[i] * DAY),
      language: 'en',
      volumeStart: v,
      volumeEnd: v,
      chapters: Array.from({ length: last - first + 1 }, (_, n) => first + n),
      contents: 'confirmed',
      queued: v === 7,
      imported: v <= 2,
      blocked: false,
    }
  })
}
export const MADOKAMI_VOLUMES = [
  { match: /^\/api\/v1\/search\/sources$/, apply: madokamiOn },
  {
    match: MAPPINGS,
    apply: (b) => {
      const like = b.find((m) => m.sourceName === 'mangadex') ?? b[0]
      return [
        ...foundLater(b),
        { ...like, id: MADOKAMI_MAPPING, sourceName: 'madokami', sourceSeriesId: 'frieren', url: 'https://manga.madokami.al', priority: 2, origin: 'TitleSearch', discoveredAt: null },
      ]
    },
  },
  {
    match: /^\/api\/v1\/sourcemapping\/quality\?seriesId=/,
    apply: (b) => ({ ...b, order: [MADOKAMI_MAPPING, ...b.order], qualityOrder: [MADOKAMI_MAPPING, ...b.qualityOrder], tiers: { ...b.tiers, [MADOKAMI_MAPPING]: 'official' } }),
  },
  { match: /^\/api\/v1\/release\/direct\?/, respond: () => madokamiVolumes() },
]

export const MADOKAMI_ACCOUNT = [
  { match: /^\/api\/v1\/settings\/madokami$/, respond: () => ({ username: 'maki_reads', password: '********' }) },
  {
    match: /^\/api\/v1\/settings\/connection-tests$/,
    apply: (b) => [...(Array.isArray(b) ? b.filter((t) => t.key !== 'madokami') : []), { key: 'madokami', ok: true, message: null, testedAt: ago(8) }],
  },
]

// AniList with everything on, the progress import and the manga list included.
export const TRACKER_SWITCHES = [
  {
    match: /^\/api\/v1\/scrobble\/status$/,
    apply: (b, d) => {
      const all = TRACKERS[0].apply(b, d)
      return {
        ...all,
        connections: all.connections.map((c) =>
          c.service === 'anilist' ? { ...c, syncReading: true, syncRatings: true, syncSoFar: false, animeSignals: true, mangaList: true, importProgress: true } : c,
        ),
      }
    },
  },
]

// Ch. 64 as if it had never downloaded, so Ch. 63 is followed by Ch. 65.
const SKIPS_64 = { passedOverOnDisk: [], nextChapterLabel: 'Ch.65', nextChapterNumber: 65 }
export const MISSING_CHAPTER = [
  { match: /^\/api\/v1\/reader\/chapter\/\d+$/, apply: (b) => ({ ...b, ...SKIPS_64 }) },
  { match: /^\/api\/v1\/reader\/chapter\/\d+\/ending$/, apply: (b) => ({ ...b, ...SKIPS_64 }) },
]

// Every started series caught up, so Home has nothing to continue.
const nothingToContinue = (b) => ({ ...b, continueReading: [] })
export const CAUGHT_UP = [{ match: /^\/api\/v1\/home\/reading(\?|$)/, apply: nothingToContinue }]

// The showcase stops in a chapter whose file is a database row only, so the strip is given the real one.
export const LAST_PAGES = [
  {
    match: /^\/api\/v1\/reader\/series\/\d+\/last-pages$/,
    respond: (d) => ({
      chapterId: d.chapters.reader,
      chapterLabel: 'Ch.63',
      page: 11,
      pageCount: 18,
      finished: false,
      contentRating: 'safe',
      pages: Array.from({ length: 9 }, (_, i) => ({ chapterId: d.chapters.reader, chapterLabel: 'Ch.63', page: 11 - i, here: i === 0 })),
      offset: 0,
      strip: false,
    }),
  },
]

export { json, seriesId }
