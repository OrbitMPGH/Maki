// Made-up API answers for states the showcase can't reach on its own.
const ago = (minutes) => new Date(Date.now() - minutes * 60000).toISOString()
const DAY = 60 * 24
const ME = { id: 1, name: 'Maki' }
const RIN = { id: 2, name: 'Rin' }
const json = (re) => new RegExp(re)
const seriesId = (d) => Number(d.url.pathname.match(/\/series\/(\d+)/)?.[1])
const get = (match, respond) => ({ match, respond })
const post = (match, respond) => ({ method: 'POST', match, respond })
const patch = (match, apply) => ({ match, apply })

// ---- Series page ----

export const seriesFields = (fields) => [patch(/^\/api\/v1\/series\/\d+$/, (b) => ({ ...b, ...fields }))]
export const RATING_CHECKPOINT = seriesFields({ rating: null, finished: false, rateHintEligible: false, ratingCheckpoint: 'hooked', provisionalRating: 7 })
export const RATE_HINT = seriesFields({ rating: null, rateHintEligible: true, ratingCheckpoint: null })
export const ARCHIVE_HINT = seriesFields({ archiveHintEligible: true })
export const ARCHIVE_DIALOG = seriesFields({ rating: null, finished: false, provisionalRating: 8 })

export const RATING_HISTORY = [get(/^\/api\/v1\/series\/\d+\/rating-history$/, () => [
  { rating: 8, final: false, atChapter: 34, origin: 'Checkpoint', createdAt: ago(40 * DAY) },
  { rating: 9, final: true, atChapter: 62, origin: 'Finish', createdAt: ago(3 * DAY) },
])]

export const NEAR_MISS = [get(/^\/api\/v1\/sourcemapping\/nearmisses\?/, () => [{
  id: 1, sourceName: 'mangapill', sourceSeriesId: 'sousou-no-frieren', title: 'Sousou no Frieren',
  url: 'https://mangapill.com/manga/sousou-no-frieren', coverUrl: null, author: 'Kanehito Yamada, Tsukasa Abe',
  language: 'en', description: 'After the party defeats the Demon King, the elf mage Frieren outlives her companions and sets out to understand them.', score: 0.52,
}])]

export const UNDO_CONVERSION = [get(/^\/api\/v1\/series\/\d+\/pageconversion\/history$/, () => ({
  convertedFiles: 64, savedBytes: 3_221_225_472, restorableFiles: 48, restorableBytes: 2_684_354_560, checkedWith: ['webp:high', 'avif:balanced+png'],
}))]

const RELEASE_ROWS = [
  ['r1', 'Kaguya-sama - Love Is War v01-07 (2017-2018) (Digital) (1r0n)', 1_620_000_000, 'Nyaa', 64, 2, [1, 7, 214, 'proposal', ['adds_missing_chapters'], 58, 6, 4]],
  ['r2', 'Kaguya-sama - Love Is War v08 (2018) (Digital) (danke-Empire)', 241_000_000, 'Nyaa', 22, 0, [8, 8, 188, 'autoGrab', [], 10, 0, 0]],
  ['r3', 'Kaguya-sama - Love Is War v09-v12 (Digital) (1r0n)', 980_000_000, 'Prowlarr: AnimeTosho', 9, 1, [9, 12, 176, 'proposal', ['over_budget'], 40, 0, 0]],
  ['r4', 'Kaguya-sama - Love Is War v26 (2022) (Digital) (LuCaZ)', 205_000_000, 'Nyaa', 1, 0, [26, 26, 150, 'ignore', [], 0, 10, 0]],
  ['r5', 'Kaguya Wants to be Confessed To Official Doujin v01 (Digital)', 160_000_000, 'Nyaa', 15, 0, [1, 1, 0, 'ignore', ['title_related_series'], 0, 0, 0, false]],
]
export const RELEASE_SEARCH = [get(/^\/api\/v1\/release\?/, (d) => ({
  query: 'Kaguya-sama Love is War', tried: ['Kaguya-sama Love is War', 'Kaguya-sama wa Kokurasetai'], minSeeders: 3, seriesId: d.series.kaguya,
  releases: RELEASE_ROWS.map(([guid, title, size, indexer, seeders, leechers, [volumeStart, volumeEnd, score, verdict, reasons, upgradeCount, alreadyMetCount, missingCount, titleMatched = true]]) => ({
    guid, title, size, indexer, seeders, leechers, protocol: 'torrent', infoUrl: null,
    parsed: { span: { volumeStart, volumeEnd, chapters: [], wholeSeries: false }, tier: 'volume', score, verdict, reasons, upgradeCount, alreadyMetCount, missingCount, titleMatched, rivalTitle: null },
  })),
}))]

function compareSnapshot(d) {
  const pg = (i, w) => ({ url: `/api/v1/reader/chapter/${d.chapters.reader}/page/${i}`, width: w, height: Math.round(w * 1.5), bytes: 380_000 + i * 20_000 })
  const rows = [
    [1, 'mangadex', 'MangaDex', 'scanlator', 94, true, 1600, 60, 34, 1.8, [1, 2, 3]],
    [2, 'weebcentral', 'Weeb Central', 'aggregator', 58, true, 1100, 38, 20, 1.2, [1, 2, 3]],
    [3, 'atsumaru', 'Atsumaru', 'aggregator', 30, false, 800, 20, 10, 0.8, [1, null, 3]],
  ]
  return {
    seriesId: d.series.frieren, running: false, mixedChapters: false, pagesAligned: true, chapterNumber: 63, commonChapters: [61, 62, 63],
    panels: rows.map(([mappingId, sourceName, displayName, tier, score, isUpgrade, w, resolutionPoints, compressionPoints, bitsPerPixel, idx]) => ({
      mappingId, sourceName, displayName, status: 'ready', error: null, chapterLabel: 'Ch. 63', aligned: true, pageCount: 18,
      pages: idx.map((p) => (p ? pg(p, w) : null)),
      quality: { tier, score, matchedFormats: [], isUpgrade, reason: null, medianWidth: w, pageCount: 18, currentTier: 'aggregator', currentScore: 31, currentWidth: 800, resolutionPoints, compressionPoints, bitsPerPixel, currentResolutionPoints: 20, currentCompressionPoints: 11, currentBitsPerPixel: 0.8 },
    })),
  }
}
export const COMPARE = [post(/^\/api\/v1\/sourcemapping\/compare$/, compareSnapshot), get(/^\/api\/v1\/sourcemapping\/compare\?/, compareSnapshot)]

export const SOURCE_SEARCH = [get(/^\/api\/v1\/search\/source\?/, (d) => [
  ['frieren-beyond-journeys-end', "Frieren: Beyond Journey's End", 'The adventure is over but life goes on for an elf mage just beginning to learn what living is all about.'],
  ['sousou-no-frieren', 'Sousou no Frieren', 'Raw chapters of Frieren at the Funeral.'],
  ['frieren-official-guidebook', "Frieren: Beyond Journey's End Official Guidebook", null],
].map(([sourceSeriesId, title, description]) => ({ sourceSeriesId, title, url: `https://example.org/series/${sourceSeriesId}`, coverUrl: `/api/v1/mediacover/${d.series.frieren}/cover.jpg`, description })))]

export const TRACKERS = [
  patch(/^\/api\/v1\/scrobble\/status$/, (b) => ({
    ...b,
    ...(b.intervalMinutes !== undefined ? { intervalMinutes: 30 } : {}),
    connections: (b.connections ?? []).map((c) => ['anilist', 'mal', 'kitsu', 'mangabaka'].includes(c.service) ? { ...c, configured: true, connected: true, username: c.username ?? 'maki_reads' } : c),
  })),
  patch(/^\/api\/v1\/settings\/scrobble$/, (b) => ({ ...b, intervalMinutes: 30 })),
]

// ---- Reader ----

export const NOTES = [
  get(/^\/api\/v1\/chapters\/\d+\/notes$/, (d) => {
    const chapterId = Number(d.url.pathname.match(/chapters\/(\d+)/)[1])
    const note = (id, author, visibility, body, mins, extra = {}) => ({
      id, chapterId, parentId: null, pageIndex: 0, visibility, body, author,
      isMine: author === ME, canEdit: author === ME, canDelete: author === ME,
      createdAt: ago(mins), editedAt: null, deleted: null, ...extra,
    })
    return [
      note(101, ME, 'shared', 'The opening panel mirrors the last page of chapter 1. Same field, fifty years later.', 26 * 60, {
        replies: [note(102, RIN, 'shared', 'Noticed that too. Those are the flowers Himmel picked.', 20 * 60, { parentId: 101, pageIndex: null })],
      }),
      note(103, ME, 'private', 'Reread this before the next anime episode.', 300),
      note(104, RIN, 'shared', "Watch Fern's hands here. ||She already knows Frieren is holding back her mana.||", 90, { replies: [] }),
    ]
  }),
  patch(/^\/api\/v1\/reader\/chapter\/\d+$/, (b) => ({ ...b, noteCount: 3, notedPages: [0] })),
]

// ---- Discover ----

export const HIDDEN_EVERYWHERE = [get(/^\/api\/v1\/recommendations\/discover\/hidden$/, () => ({
  terms: [{ kind: 'genre', name: 'Horror' }, { kind: 'genre', name: 'Ecchi' }, { kind: 'tag', name: 'Gore' }],
}))]

const SHORTLISTED = [
  { id: 222, savedFrom: 'rail:trending', days: 70, statusChange: { from: 'Ongoing', to: 'Hiatus' }, newChapters: 12 },
  { id: 2238, note: 'Recommended by a friend. The art school arc is the best part.', savedFrom: 'creator', savedFromDetail: 'Tsubasa Yamaguchi', days: 200 },
  { id: 3347, savedFrom: 'search', days: 20 },
  { id: 6886, savedFrom: 'importlist', savedFromDetail: 'AniList', days: 5, newChapters: 3 },
]

async function shortlist(d) {
  const entries = []
  for (const s of SHORTLISTED) {
    const detail = await d.api(`/recommendations/detail/${s.id}`).catch(() => null)
    if (!detail) continue
    entries.push({
      mangaBakaId: s.id, title: detail.title, type: 'manga', hasAnime: false, note: s.note ?? null,
      savedFrom: s.savedFrom, savedFromDetail: s.savedFromDetail ?? null, createdAtUtc: ago(s.days * DAY),
      statusChange: s.statusChange ?? null, newChapters: s.newChapters ?? null, library: null,
      item: {
        providerId: String(s.id), title: detail.title, coverUrl: detail.coverUrl ?? null,
        thumbUrl: detail.thumbUrl ?? detail.coverUrl ?? null, thumbUrlHiDpi: detail.thumbUrlHiDpi ?? null,
        year: detail.year ?? null, description: detail.description ?? null, status: detail.status ?? null,
        rating: detail.rating ?? null, totalChapters: detail.totalChapters ?? null,
        matchedGenres: (detail.genres ?? []).slice(0, 2), matchedTags: [], authorMatch: false,
        relationKind: null, relatedToTitle: null, becauseOfTitle: null,
      },
    })
  }
  return { catalogueAvailable: true, entries }
}
export const SHORTLIST = [
  get(/^\/api\/v1\/shortlist$/, shortlist),
  get(/^\/api\/v1\/shortlist\/ids$/, () => ({ ids: SHORTLISTED.map((s) => s.id), count: SHORTLISTED.length })),
]

// ---- Settings ----

export const API_KEYS = [get(/^\/api\/v1\/account\/apikeys$/, () => [
  { id: 1, name: 'Reading app', prefix: 'mk_a1b2', scope: 'Opds', createdAt: ago(60 * DAY), lastUsedAt: ago(120), revokedAt: null },
  { id: 2, name: 'Home automation', prefix: 'mk_c3d4', scope: 'Full', createdAt: ago(20 * DAY), lastUsedAt: null, revokedAt: null },
  { id: 3, name: 'Old laptop', prefix: 'mk_e5f6', scope: 'Full', createdAt: ago(300 * DAY), lastUsedAt: ago(120 * DAY), revokedAt: ago(100 * DAY) },
])]

const RELEASE_NOTES = "## What's new\n\n- Offline reading keeps your place\n- Faster library imports\n\n## Fixes\n\n- The reader no longer jumps on rotate"
const update = (d, extra = {}) => ({
  currentVersion: (d.version ?? 'v0.37.0').replace(/^v/, ''), isDevBuild: false, isDocker: false, updateAvailable: true,
  latestVersion: '0.38.0', releaseUrl: 'https://github.com/OrbitMPGH/Maki/releases', releaseNotes: RELEASE_NOTES,
  checkedAt: ago(45), runtime: 'desktop', updateReady: true, ...extra,
})
export const UPDATE_DESKTOP = [get(/^\/api\/v1\/system\/update$/, (d) => update(d))]
export const UPDATE_DOCKER = [get(/^\/api\/v1\/system\/update$/, (d) => update(d, { isDocker: true, runtime: 'docker', updateReady: false }))]

export const OPDS = [patch(/^\/api\/v1\/settings\/opds$/, (b) => ({
  ...b, enabled: true, trackProgress: true, hasToken: true, tokenPrefix: 'f07be2', feedUrl: '/api/v1/opds/f07be2c19a44d85e7a30', komga: true,
}))]
export const KAVITA_SYNC = [patch(/^\/api\/v1\/reader\/used$/, (b) => ({ ...b, used: true, kavita: true }))]
export const KAVITA = [
  patch(/^\/api\/v1\/settings\/kavita$/, (b) => ({ ...b, url: 'http://192.168.1.20:5000', apiKey: 'kavita-example-key', pathMapFrom: '/data/manga', pathMapTo: '/manga', userId: 1, resolvedUserId: 1 })),
  patch(/^\/api\/v1\/settings\/connection-tests$/, (b) => [...(Array.isArray(b) ? b.filter((t) => t.key !== 'kavita') : []), { key: 'kavita', ok: true, message: null, testedAt: ago(12) }]),
  get(/^\/api\/v1\/settings\/kavita\/libraries$/, () => [{ id: 1, name: 'Manga' }, { id: 2, name: 'Webtoons' }]),
  patch(/^\/api\/v1\/settings\/scrobble$/, (b) => ({ ...b, libraryIds: '1' })),
]

export const PAGE_CONVERSION_RUNNING = [patch(/^\/api\/v1\/pageconversion$/, (b) => ({
  ...b,
  settings: { ...(b.settings ?? {}), format: 'webp', stop: 'balanced', pngLossless: true },
  pass: { state: 'running', hold: null, currentFile: 'ONE PIECE (1997)/ONE PIECE Ch.12.cbz', totals: { startedAtUtc: ago(40), finishedAtUtc: null, converted: 118, unchanged: 9, hardlinked: 0, failed: 0, savedBytes: 1_717_986_918 } },
  library: { ...(b.library ?? {}), convertedFiles: 530, savedBytes: 11_811_160_064, pendingFiles: 1290, queuedFiles: 6, trashBytes: 6_549_825_126, trashFiles: 118, trashDays: 14 },
}))]

export const RECYCLE_BIN = [
  get(/^\/api\/v1\/recyclebin$/, (d) => {
    const fr = "Frieren: Beyond Journey's End", frDir = "Frieren Beyond Journey's End (2020)"
    const rows = [
      [1, d.series.frieren, fr, frDir, "Frieren Beyond Journey's End Ch.18.cbz", 31_000_000, 'readCleanup', 2, null, [{ number: 18, volume: null, language: 'en' }]],
      [2, d.series.frieren, fr, frDir, "Frieren Beyond Journey's End Ch.19.cbz", 29_500_000, 'readCleanup', 2, null, [{ number: 19, volume: null, language: 'en' }]],
      [3, d.series.kaguya, 'Kaguya-sama: Love is War', 'Kaguya-sama Love is War (2016)', 'Kaguya-sama Love is War Vol.03.cbz', 142_000_000, 'removeChapter', 5, 'Maki', [{ number: 21, volume: 3, language: 'en' }, { number: 22, volume: 3, language: 'en' }]],
      [4, d.series.onePiece, 'ONE PIECE', 'ONE PIECE (1997)', 'ONE PIECE Ch.12.cbz', 22_000_000, 'deleteFile', 10, 'Maki', [{ number: 12, volume: null, language: 'en' }]],
    ]
    return {
      retentionDays: 14, totalBytes: 262_500_000,
      entries: rows.map(([id, sid, seriesTitle, folder, fileName, size, reason, daysAgo, deletedBy, chapters]) => ({
        id, seriesId: sid, seriesTitle, seriesExists: true, fileName, relativePath: `${folder}/${fileName}`, size, reason,
        deletedAt: ago(daysAgo * DAY), deletedBy, expiresAt: ago(-(14 - daysAgo) * DAY), missing: false, chapters,
      })),
    }
  }),
  get(/^\/api\/v1\/recyclebin\/retention$/, () => ({ days: 14 })),
]

export const TWO_FACTOR = [
  get(/^\/api\/v1\/account\/2fa$/, () => ({ enabled: false, hasAuthenticator: false, recoveryCodesLeft: 0, available: true, hasPassword: true, ssoDelegated: false })),
  post(/^\/api\/v1\/account\/2fa\/setup$/, () => ({ sharedKey: 'JBSW Y3DP EHPK 3PXP', authenticatorUri: 'otpauth://totp/Maki:maki?secret=JBSWY3DPEHPK3PXP&issuer=Maki' })),
]

// ---- First run ----

export const SETUP_GUIDE = [patch(/^\/api\/v1\/settings\/setup$/, (b) => ({ ...b, completed: false }))]
export const METADATA_GATE = [
  patch(/^\/api\/v1\/settings\/metadata$/, (b) => ({ ...b, dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false })),
  get(/^\/api\/v1\/settings\/metadata\/dump-progress$/, () => ({
    running: true, phase: 'downloading', downloadedBytes: 1_153_433_600, totalBytes: 1_887_436_800,
    indexProgress: null, bytesPerSecond: 14_680_064, estimatedSecondsRemaining: 50, startedAt: ago(2), finishedAt: null, lastInstalled: false, lastError: null,
  })),
]
export const FIRST_ACCOUNT = [patch(/^\/initialize\.json$/, (b) => ({ ...b, setupNeeded: true }))]

// ---- Import ----

const hit = (providerId, title, year, status, totalChapters) => ({ providerId, title, coverUrl: null, year, status, description: null, totalChapters })

function scanCandidates(d) {
  const rows = [
    ['Blue Period (2017) [Digital]', 'Blue Period', 60, 60, [hit('2238', 'Blue Period', 2017, 'Ongoing', 160)]],
    ['March Comes in Like a Lion v01-17', 'March Comes in Like a Lion', 17, 17, [hit('3347', 'March Comes in Like a Lion', 2007, 'Ongoing', 200)], null, 'new', { matchSource: 'comicInfo', matchHint: '3-gatsu no Lion' }],
    ['Skip and Loafer [Seven Seas]', 'Skip and Loafer', 10, 10, [hit('86', 'Skip and Loafer', 2018, 'Ongoing', 70)]],
    ['mushishi', 'mushishi', 10, 10, [hit('13246', 'Mushishi', 1999, 'Completed', 50)]],
    ['Look Back (2021)', 'Look Back', 1, 1, [hit('9465', 'Look Back', 2021, 'Completed', 1)]],
    ['Blue Giant v01-10', 'Blue Giant', 10, 10, [hit('2447', 'Blue Giant', 2013, 'Completed', 80)]],
    ['Insomniacs After School', 'Insomniacs After School', 0, 0, [hit('5201', 'Insomniacs After School', 2019, 'Completed', 123)]],
    ['apothecary diaries', 'apothecary diaries', 40, 38, [hit('222', 'The Apothecary Diaries', 2017, 'Ongoing', 80), hit('84242', 'The Apothecary Diaries (Novel)', 2011, 'Ongoing', 15)]],
    ['Delicious in Dungeon [Yen Press]', 'Delicious in Dungeon', 97, 97, [hit('6886', 'Delicious in Dungeon', 2014, 'Completed', 97)]],
    ['Kaguya-sama Love is War', 'Kaguya-sama Love is War', 28, 28, [hit('10236', 'Kaguya-sama: Love is War', 2015, 'Completed', 281)], d.series.kaguya, 'inLibrary', { matchSource: 'library' }],
    ['ONE PIECE', 'ONE PIECE', 105, 105, [hit('10237', 'ONE PIECE', 1997, 'Ongoing', 1130)], d.series.onePiece, 'inLibrary', { matchSource: 'library' }],
    ['zz_unsorted_scans_2019', 'zz unsorted scans 2019', 3, 0, []],
    ['Misc oneshots', 'Misc oneshots', 5, 1, []],
  ]
  return rows.map(([folderName, cleanedTitle, comicCount, recognizedCount, matches, existingSeriesId = null, kind = 'new', extra = {}]) => ({
    folderName, cleanedTitle, comicCount, recognizedCount, matches, existingSeriesId, kind, matchSource: matches.length ? 'folder' : null, matchHint: null, ...extra,
  }))
}

function importPlans() {
  const f = (name, source, kind, action, size, number, extra = {}) => ({
    name, source, entry: null, kind, action, aside: null, size, number, volume: null, volumeEnd: null, chapters: null, unlinked: null, loneFile: false, ...extra,
  })
  const vol1 = (title, source, size) => [f(`${title} Vol.1.cbz`, source, 'cbz', 'register', size, null, { volume: 1, volumeEnd: 1 })]
  const rows = [
    ['Blue Period (2017) [Digital]', 'Blue Period', 'rename', 'Blue Period (2017)', [
      f('Blue Period Ch.1.cbz', 'Blue Period - c001.cbz', 'cbz', 'register', 24_000_000, '1'),
      f('Blue Period Ch.2.cbz', 'Blue Period - c002.zip', 'zip', 'build', 22_500_000, '2'),
    ]],
    ['apothecary diaries', 'The Apothecary Diaries', 'rename', 'The Apothecary Diaries (2017)', [
      f('The Apothecary Diaries Ch.9.cbz', 'broken.cbz', 'cbz', 'rebuildInPlace', 19_000_000, '9', { aside: 'broken.cbz.bak', unlinked: 'noMatchingChapter' }),
    ], { skipped: [{ name: 'Thumbs.db.cbz', reason: 'unreadable' }, { name: 'Ch 003 (copy).cbz', reason: 'duplicate' }] }],
    ['Delicious in Dungeon [Yen Press]', 'Delicious in Dungeon', 'keep', 'Delicious in Dungeon [Yen Press]', vol1('Delicious in Dungeon', 'Vol 1.cbz', 180_000_000)],
    ['March Comes in Like a Lion v01-17', 'March Comes in Like a Lion', 'rename', 'March Comes in Like a Lion (2007)', vol1('March Comes in Like a Lion', '3-gatsu no Lion v01.cbz', 160_000_000)],
    ['Skip and Loafer [Seven Seas]', 'Skip and Loafer', 'rename', 'Skip and Loafer (2018)', vol1('Skip and Loafer', 'Skip and Loafer v01.cbz', 150_000_000)],
    ['mushishi', 'Mushishi', 'rename', 'Mushishi (1999)', vol1('Mushishi', 'mushishi_01.cbz', 140_000_000)],
    ['Look Back (2021)', 'Look Back', 'keep', 'Look Back (2021)', [f('Look Back Ch.1.cbz', 'Look Back.cbz', 'cbz', 'register', 90_000_000, '1', { loneFile: true })]],
    ['Blue Giant v01-10', 'Blue Giant', 'rename', 'Blue Giant (2013)', vol1('Blue Giant', 'Blue Giant v01.cbz', 170_000_000)],
    ['Insomniacs After School', null, 'keep', null, null, { error: 'The folder holds no readable comic files.', linkDeferred: false, writesCover: false }],
  ]
  return rows.map(([folderName, seriesTitle, folderAction, target, files, extra = {}]) => ({
    folderName, error: null, seriesTitle, existingSeriesId: null, folderAction, targetFolderName: target, seriesFolderName: target,
    linkDeferred: true, writesCover: true, kind: 'new', skipped: null, files, ...extra,
  }))
}

function importBatches(d) {
  const bf = (id, originalFolderName, folderName, sid, seriesTitle, createdSeries, folderAction, fileCount, extra = {}) => ({
    id, originalFolderName, folderName, seriesId: sid, seriesTitle, createdSeries, folderAction, fileCount,
    builtCount: 0, undoneAt: null, linkPending: false, seriesGone: false, diskPending: false, ...extra,
  })
  return [
    {
      batchId: 'b-recent', rootFolderId: 1, createdAt: ago(300),
      folders: [
        bf(11, 'Frieren (2020) [Digital]', "Frieren Beyond Journey's End (2020)", d.series.frieren, "Frieren: Beyond Journey's End", true, 'rename', 62, { builtCount: 3 }),
        bf(12, 'kaguya-sama extras', 'Kaguya-sama Love is War (2016)', d.series.kaguya, 'Kaguya-sama: Love is War', false, 'merge', 6),
      ],
    },
    {
      batchId: 'b-older', rootFolderId: 1, createdAt: ago(7 * DAY),
      folders: [bf(13, 'ONE PIECE [Retail]', 'ONE PIECE (1997)', d.series.onePiece, 'ONE PIECE', true, 'rename', 17, { undoneAt: ago(6 * DAY) })],
    },
  ]
}

export const IMPORT = [
  get(/^\/api\/v1\/libraryimport\/scan\?/, scanCandidates),
  post(/^\/api\/v1\/libraryimport\/plan$/, importPlans),
  get(/^\/api\/v1\/libraryimport\/batches/, importBatches),
]

function mihon(d) {
  const upTo = (n) => Array.from({ length: n }, (_, i) => i + 1)
  const m = (index, title, author, extra = {}) => ({
    index, title, author, categories: ['Reading'], aniListId: null, malId: null, kitsuId: null, mangaBakaId: null,
    readNumbers: [], trackerLastRead: null, chapterCount: 0, readCount: 0, ...extra,
  })
  return {
    parse: {
      skippedNonLibrary: 4, categoryCount: 3,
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
        { index: 4, status: 'needsReview', matchedBy: 'title', match: null, candidates: [hit('222', 'The Apothecary Diaries', 2017, 'Ongoing', 80), hit('84242', 'The Apothecary Diaries (Novel)', 2011, 'Ongoing', 15)], library: 'none', seriesId: null },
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
  post(/^\/api\/v1\/mihonimport\/parse$/, (d) => mihon(d).parse),
  post(/^\/api\/v1\/mihonimport\/resolve$/, (d) => withCovers(d, mihon(d).resolve)),
]

// ---- v0.39.0 ----

const ARC = 'Intel(R) Arc(TM) A310 LP Graphics (dGPU)'
const GPUS = [
  { kind: 'discrete', name: ARC, problem: null, pci: '0000:03:00.0' },
  { kind: 'integrated', name: 'Intel(R) UHD Graphics 770 (iGPU)', problem: null, pci: '0000:00:02.0' },
]
const RUNTIME_INSTALLED = { state: 'installed', percent: null, version: '26.44.40734.8-igc2.43.9', source: 'download', bytes: 429_194_781, problem: null }
const SETUP_NONE = { state: 'none', device: null, engine: null, seconds: null, ratio: null, openVinoFailed: false, pending: false, gpuName: null, defaultModel: null, measure: null }
const engineWith = (extra) => ({ openVino: true, forced: null, gpus: GPUS, gpuRuntime: null, models: [], calibration: 'idle', platform: 'linux', ...extra })
const modelId = (catalog, re, fallback) => catalog.find((m) => re.test(m.id))?.id ?? fallback

let upscaleRun = null
const measured = () => {
  const step = (id, extra = {}) => ({ id, state: 'done', percent: null, seconds: null, bytes: null, detail: null, ...extra })
  return {
    id: upscaleRun, device: 'gpu:discrete', state: 'done', failedStep: null, problem: null,
    steps: [step('runtime', { detail: 'installed', bytes: 429_194_781 }), step('test'), step('compare'), step('time', { seconds: 0.31 })],
    result: { device: 'gpu:discrete', engine: null, seconds: 0.31, ratio: null, openVinoFailed: false, pending: false, gpuName: ARC },
  }
}
const beforeSetup = (b) => ({
  ...b,
  settings: { ...b.settings, enabled: false, device: 'auto' },
  catalog: (b.catalog ?? []).map((m) => (m.bundled ? m : { ...m, status: 'missing', error: null })),
  cache: { bytes: 0, files: 0 }, queue: { pending: 0, working: 0 },
  engine: engineWith({ gpuRuntime: { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null } }),
  setup: { ...SETUP_NONE, measure: upscaleRun ? measured() : null },
})

export const UPSCALING_SETUP = [
  patch(/^\/api\/v1\/upscaling$/, beforeSetup),
  post(/^\/api\/v1\/upscaling\/setup\/measure$/, async (d) => { upscaleRun = d.body?.runId ?? 'docshots'; return beforeSetup(await d.api('/upscaling')) }),
  post(/^\/api\/v1\/upscaling\/setup\/rescan$/, async (d) => beforeSetup(await d.api('/upscaling'))),
]

export const UPSCALING_DONE = [patch(/^\/api\/v1\/upscaling$/, (b) => {
  const catalog = b.catalog ?? []
  const maki = modelId(catalog, /^maki/, 'maki-2x'), esrgan = modelId(catalog, /esrgan/, 'realesrgan-av3')
  const onGpu = (model) => ({ model, engine: 'openvino-gpu', device: ARC, streams: null, pinned: null, measured: null })
  return {
    ...b,
    settings: { ...b.settings, enabled: true, models: [maki, esrgan], device: 'gpu:discrete', cpuEngine: 'auto' },
    catalog: catalog.map((m) => ([maki, esrgan].includes(m.id) ? { ...m, status: 'ready', error: null } : m)),
    cache: { bytes: 851_443_712, files: 784 }, queue: { pending: 0, working: 0 },
    engine: engineWith({ gpuRuntime: RUNTIME_INSTALLED, models: [onGpu(maki), onGpu(esrgan)] }),
    setup: { ...SETUP_NONE, state: 'done', device: 'gpu:discrete', seconds: 0.31, gpuName: ARC, defaultModel: esrgan },
  }
})]

export const WATERMARKS = [
  get(/^\/api\/v1\/settings\/watermarks$/, () => ({
    enabled: true, series: 6, files: 412, searched: 1286, total: 2140,
    working: { series: 'Kaguya-sama: Love is War', phase: 'searching', file: 37, files: 112, holding: false }, idle: false,
  })),
  patch(/^\/api\/v1\/health\/running$/, (b) => ({
    ...b, process: { ...(b.process ?? {}), cpuPercent: 7 },
    items: [
      { kind: 'watermarkScan', done: 1286, total: 2140, detail: 'Kaguya-sama: Love is War', phase: 'searching', startedAtUtc: ago(26), control: null },
      ...(b.items ?? []).filter((i) => i.kind !== 'watermarkScan'),
    ],
  })),
]

const LOG_DATA = [
  [330, 'INF', 'Startup', 'Maki 0.39.0 started on port 8990 (Docker, linux-x64)'],
  [329.5, 'INF', 'Database', 'Migrations are up to date'],
  [329, 'INF', 'MetadataDump', 'Catalogue snapshot is current (refreshed 2 days ago)'],
  [328, 'INF', 'CatalogueIndexCache', 'Loaded the catalogue indexes from their snapshot in 0.30s'],
  [300, 'INF', 'RefreshSeriesJob', 'Refreshed 42 series in 18.4s: 6 new chapters'],
  [299, 'INF', 'MonitorService', "Frieren: Beyond Journey's End: 1 wanted chapter queued from MangaDex"],
  [298, 'INF', 'DownloadWorker', "Frieren: Beyond Journey's End Ch. 64 downloaded from MangaDex (18 pages, 6.1 MB)"],
  [240, 'INF', 'UpscaleCalibration', 'Maki 2x on the GPU: 0.31 s a page on Intel Arc A310 LP'],
  [180, 'WRN', 'SourceClient', 'weebcentral answered 429 Too Many Requests, retrying in 30 s'],
  [179, 'INF', 'SourceClient', 'weebcentral answered after a retry'],
  [150, 'INF', 'WatermarkScanWorker', 'Learned the stamp on Kaguya-sama: Love is War from 24 pages'],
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
export const LOGS = [
  patch(/^\/api\/v1\/logs\/settings$/, (b) => ({ ...b, logDir: '/config/logs' })),
  get(/^\/api\/v1\/logs\/live/, (d) => {
    const all = LOG_DATA.map(([min, level, component, message, exception], i) => ({ id: i + 1, time: ago(min), level, component, message, exception: exception ?? null }))
    const entries = Number(d.url.searchParams.get('after') ?? 0) > 0 ? [] : all
    return { entries, latestId: all.length, total: entries.length, components: [...new Set(all.map((e) => e.component))].sort(), runId: 'docshots', truncated: false }
  }),
  get(/^\/api\/v1\/logs\/files$/, () => [
    { name: 'maki-20261203.log', size: 1_843_200, modified: ago(2), main: true },
    { name: 'maki-20261202.log', size: 4_620_288, modified: ago(DAY), main: false },
    { name: 'maki-20261201.log', size: 3_981_312, modified: ago(2 * DAY), main: false },
  ]),
]

export const READER_CONTINUOUS = [patch(/^\/api\/v1\/reader\/chapter\/\d+$/, (b) => ({
  ...b, prefs: { ...(b.prefs ?? {}), mode: 'vertical', fit: 'width', maxWidth: 900, adaptiveScroll: true },
}))]

export const SCANLATION_GROUPS = [get(/^\/api\/v1\/scanlationgroups\/series\/\d+$/, () => ({
  preferred: [], blocked: ['Fast Raws MTL'], global: { preferred: [], blocked: [] },
  seen: [
    { name: 'Frieren Fan Translations', chapters: 118 },
    { name: 'Elf Ear Scans', chapters: 31 },
    { name: 'Frieren Fan Translations, Elf Ear Scans', chapters: 4 },
    { name: 'Fast Raws MTL', chapters: 22, machineTranslation: true },
  ],
  sources: ['mangadex'], unreachable: [],
  taken: {
    groups: [
      { name: 'Frieren Fan Translations', chapters: 112, preferred: false, mainGroup: true, machineTranslation: false },
      { name: 'Elf Ear Scans', chapters: 9, preferred: false, mainGroup: false, machineTranslation: false },
      { name: 'Frieren Fan Translations, Elf Ear Scans', chapters: 4, preferred: false, mainGroup: true, machineTranslation: false },
    ],
    kept: 3, incomplete: 2, machine: 6,
  },
}))]

export const SOURCE_ORDER_MANUAL = [patch(/^\/api\/v1\/sourcemapping\/quality\?seriesId=/, (b) => ({ ...b, seriesMode: 'manual', mode: 'manual' }))]
export const UPGRADES_UNREAD_ONLY = [patch(/^\/api\/v1\/settings\/upgrades$/, (b) => ({ ...b, enabled: true, unreadOnly: true }))]

export const STACKED_NOTIFICATION = [
  patch(/^\/api\/v1\/inbox(\?|$)/, (b, d) => d.url.searchParams.get('before') ? b : {
    ...b, unread: (b.unread ?? 0) + 1,
    items: [{
      id: 990001, type: 'chapterDownloaded', level: 'info', title: "Frieren: Beyond Journey's End", body: '20 chapters ready to read',
      seriesId: d.series.frieren, chapterId: null, url: `/series/${d.series.frieren}`, coverUrl: `/api/v1/mediacover/${d.series.frieren}/cover.jpg`,
      createdAt: ago(6), read: false, badge: null, repeatCount: 3,
    }, ...(b.items ?? [])],
  }),
  patch(/^\/api\/v1\/inbox\/unread-count$/, (b) => ({ ...b, count: (b.count ?? 0) + 1 })),
]

export { json, seriesId }
