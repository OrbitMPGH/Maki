import { fileURLToPath } from 'node:url'
import * as FAKE from './fakes.mjs'

export const DEFAULTS = { scale: 2, background: 'tinted', accent: 'blush', localStorage: { 'star-nudge-dismissed': '1', 'maki-language': 'en', 'sidebar-collapsed': '1' } }
const SIDEBAR = { 'sidebar-collapsed': '0' }
export const SERIES = { frieren: 'Frieren: Beyond Journey', kaguya: 'Kaguya-sama', onePiece: 'ONE PIECE', ouran: 'Ouran High School Host Club' }
export const CHAPTERS = { reader: { series: 'frieren', number: 63 }, readerLast: { series: 'frieren', number: 64 } }
export const STATES = {
  removed: [{ series: 'Frieren', numbers: [18, 19, 20] }], delisted: [{ series: 'Frieren', numbers: [2.2, 30] }],
  missing: [{ series: 'Frieren', numbers: [27, 28] }, { series: 'ONE PIECE', numbers: [3, 4, 5, 6] }],
  wanted: [{ series: 'Frieren', numbers: [65, 66, 67, 68, 69, 70, 71, 72] }], archived: ['Ouran High School Host Club'],
}
const ago = (m) => new Date(Date.now() - m * 60000).toISOString()
export const REWRITES = [
  { match: /^\/api\/v1\/system\/status$/, apply: (body, d) => ({ ...body, ...(d.version ? { version: d.version.replace(/^v/, ''), isDevBuild: false } : {}), upgradedFrom: null }) },
  { match: /^\/api\/v1\/settings\/setup$/, apply: (body) => ({ ...body, completed: true }) },
  { match: /^\/api\/v1\/settings\/announcements$/, apply: (body) => ({ ...body, language: false, appearance: false }) },
  ...FAKE.SOURCE_SEARCH, ...FAKE.TRACKERS,
]

function busyQueue(d) {
  const base = { retryCount: 0, nextAttempt: null, errorKey: null, errorParams: null, errorMessage: null, completedAt: null, origin: 'manual', upgrade: null, priority: 'normal', rootFolderId: 1, chapterTitle: null, chapterVolume: null }
  const item = (id, sid, seriesTitle, extra) => ({ ...base, id, seriesId: sid, seriesTitle, seriesCoverUrl: `/api/v1/mediacover/${sid}/cover.jpg`, ...extra })
  return [
    item(90001, d.series.kaguya, 'Kaguya-sama: Love is War', { chapterId: 0, releaseTitle: 'Kaguya-sama - Love is War v01-v28 (2016-2023) (Digital) (1r0n)', chapterNumber: null, sourceName: 'torrent', status: 'Downloading', pagesTotal: 100, pagesDone: 42, queuedAt: ago(9) }),
    item(90002, d.series.frieren, "Frieren: Beyond Journey's End", { chapterId: null, releaseTitle: null, chapterNumber: '65', sourceName: 'mangadex', status: 'Downloading', pagesTotal: 18, pagesDone: 11, queuedAt: ago(2), origin: 'monitor' }),
    item(90003, d.series.frieren, "Frieren: Beyond Journey's End", { chapterId: null, releaseTitle: null, chapterNumber: '66', sourceName: 'mangadex', status: 'Queued', pagesTotal: 0, pagesDone: 0, queuedAt: ago(2), origin: 'monitor' }),
  ]
}
const QUEUE_BUSY = [
  { match: /^\/api\/v1\/queue\?/, apply: (body, d) => { const sid = Number(d.url.searchParams.get('seriesId')) || null, items = busyQueue(d).filter((i) => !sid || i.seriesId === sid); return { ...body, items: [...items, ...body.items], total: body.total + items.length } } },
  { match: /^\/api\/v1\/queue\/summary$/, apply: (body) => ({ ...body, active: 3 }) },
]
const MATCHING = [
  { match: /^\/api\/v1\/series\/\d+$/, apply: (body) => ({ ...body, sourceMatchPending: true }) },
  { match: /^\/api\/v1\/sourcemapping\?seriesId=/, apply: (body) => body.filter((m) => ['mangadex', 'atsumaru'].includes(m.sourceName)) },
]
const matchingEvents = (seriesId) => [['weebcentral', 'Matched'], ['topmanhua', 'Searching'], ['mangapill', 'Searching']].map(([sourceName, state]) => ({ target: 'sourceMatchProgress', arguments: [{ seriesId, sourceName, state }] }))
const frieren = (d) => `/series/${d.series.frieren}`, frierenChapters = (d) => `/series/${d.series.frieren}?tab=chapters`, reader = (d) => `/read/${d.chapters.reader}`
const kaguya = (d) => `/series/${d.series.kaguya}`
const settings = (id) => ({ path: `/settings?s=${id}`, capture: { css: `#setting-${id}` }, settleMs: 1800 })
const modal = (css = '.mantine-Modal-content', extra = {}) => ({ capture: { css, ...extra }, pad: 0 })
const SHOW_READER_BARS = [{ waitFor: '.reader-bar-bottom' }, { wait: 1200 }, { tap: [0.5, 0.5] }, { wait: 600, settle: 0 }, { hover: '.reader-bar-top' }]
const OPEN_READER_SETTINGS = [...SHOW_READER_BARS, { click: { label: 'Reader settings' } }, { waitFor: '.reader-settings' }]
const SERIES_MORE = [{ click: { css: '.series-hero [aria-label="More actions"]' } }, { waitFor: '.mantine-Menu-dropdown' }]
const UPSCALING_WIZARD = { path: '/settings?s=upscaling', rewrites: FAKE.UPSCALING_SETUP, ...modal(), steps: [{ wait: 1500 }, { click: { css: '#setting-upscaling input[role=switch]' } }, { waitFor: '.mantine-Modal-content' }, { wait: 1000 }], note: 'Faked: an Intel Arc and integrated graphics; nothing measured' }
const WIZARD_NEXT = [{ click: { css: '.mantine-Modal-content button', text: 'Next' } }, { wait: 1200 }]
const DISCOVER_MODAL = { css: '.mantine-Modal-content:has(.discover-modal-root)' }
const WHERE_NEXT_HOP = (nth) => [{ click: 'Where next' }, { waitFor: '.where-next-rail .discover-card-action' }, { wait: 1500 }, { click: { css: '.where-next-rail .discover-card-action', nth } }, { wait: 2500 }]
const WHERE_NEXT = { path: '/discover?open=1451', steps: [{ waitFor: '.discover-modal-root' }, { wait: 1500 }, ...WHERE_NEXT_HOP(1), ...WHERE_NEXT_HOP(2)] }
const OPEN_TRAIL = [{ click: { css: '.trail-grow-count' } }, { wait: 1200 }]
const TAG = 'Found Family'
const OPEN_TAGS = [{ click: 'Genres' }, { waitFor: 'input[placeholder="Search tags"]' }, { wait: 600 }]
const TAG_FILTER = { path: '/discover/recommended', steps: [...OPEN_TAGS, { type: TAG, into: 'input[placeholder="Search tags"]' }, { wait: 1500 }, { click: { label: `Include ${TAG}` } }, { wait: 1200 }, { click: { css: 'label', text: 'Defining' } }, { wait: 1500 }] }
const BROWSE_TAGS = [...OPEN_TAGS, { click: { label: 'Browse tags' } }, { waitFor: '.mantine-Menu-dropdown' }, { click: { css: '[role=menuitem]', text: 'Browse tags to include' } }, { waitFor: '.tag-browser-tile' }, { wait: 1200 }]
const SCROLL_TO_CHAPTERS = { scrollHeading: 'Chapters' }
const SELECT_CHAPTERS = (rows) => [SCROLL_TO_CHAPTERS, { click: { css: 'main button', text: 'Select' } }, { wait: 600 }, ...rows.map((nth) => ({ click: { css: 'main tbody tr td:nth-child(2)', nth }, settle: 300 })), SCROLL_TO_CHAPTERS]
const CHAPTER_MENU = (item) => [{ click: { css: 'main button', text: 'More' } }, { waitFor: '.mantine-Menu-dropdown' }, { click: { css: '[role=menuitem]', text: item } }, { waitFor: '.mantine-Modal-content' }, { wait: 800 }]
const RENUMBER = { path: frierenChapters, steps: [...SELECT_CHAPTERS([4, 5, 6, 7]), ...CHAPTER_MENU('Renumber'), { type: '201', into: '[role=dialog] input' }, { click: { css: '[role=dialog] label', text: 'Set the volume' } }, { wait: 500 }, { eval: () => [...document.querySelectorAll('[role=dialog] input:not([type=checkbox])')].at(-1)?.focus() }, { key: '2' }, { wait: 800 }] }
const IMPORT_SCAN_STEPS = [{ click: { css: '.import-root-select' } }, { waitFor: '.list-control-menu [role^=menuitem]' }, { click: { css: '.list-control-menu [role^=menuitem]' } }, { click: { css: 'button', text: 'Scan' } }, { wait: 1500 }]
const LOG_VIEWER_STEPS = [{ wait: 1500 }, { click: 'Open log viewer' }, { waitFor: '.log-viewer-lines' }, { wait: 1200 }, { click: { css: '.log-line[data-level="ERR"] .log-line-more' } }, { wait: 600 }]
const SETTINGS_SECTIONS = [
  'appearance', 'home-screen', 'series-page', 'reader', 'accessibility', 'keyboard-shortcuts', 'ratings', 'offline-reading', 'koreader-sync', 'root-folders', 'naming',
  'page-conversion', 'monitoring', 'downloads', 'languages', 'sources', 'indexer', 'downloadclient', 'profiles', 'upgrades', 'scrobbling', 'import-lists', 'notifications',
  'backup', 'network', 'sign-in', 'signin-page', 'oidc', 'users', 'notification-prefs', 'push-notifications', 'language', 'progress', 'rating-prompts', 'reading-status',
  'auto-tag-rules', 'drop-folder', 'library-files', 'root-folder-rules', 'recycle-bin', 'read-cleanup', 'credit-scan', 'metadata', 'recommendations', 'smart-download',
  'flaresolverr', 'formats', 'volume-releases', 'kavita', 'suwayomi', 'opds', 'health', 'updates',
]
const row = (name, path, extra = {}) => ({ name, path, ...extra })
const cap = (prefix, path, items) => items.map(([n, capture, extra]) => ({ name: `${prefix}/${n}`, path, capture, ...extra }))

export const SHOTS = [
  ...[
    ['home', '/home', { capture: 'full' }], ['home-top', '/home'], ['home-sidebar', '/home', { localStorage: SIDEBAR, note: 'Sidebar layout' }],
    ['library', '/library'], ['library-sidebar', '/library', { localStorage: SIDEBAR, note: 'Sidebar layout' }], ['library-full', '/library', { capture: 'full' }],
    ['discover', '/discover'], ['discover-full', '/discover', { capture: 'full', note: 'The whole scrollable page' }],
    ['discover-recommended', '/discover/recommended', { capture: 'full' }], ['discover-taste', '/discover/taste', { capture: 'full' }], ['discover-shortlist', '/discover/shortlist'],
    ['series', frieren], ['series-full', frieren, { capture: 'full' }], ['series-sidebar', frieren, { localStorage: SIDEBAR, note: 'Sidebar layout' }],
    ['series-chapters', frierenChapters, { capture: 'full' }], ['series-files', (d) => `/series/${d.series.frieren}?tab=files`],
    ['activity', '/activity', { rewrites: QUEUE_BUSY }], ['activity-upcoming', '/activity?tab=upcoming', { capture: 'full' }], ['activity-upgrades', '/activity?tab=upgrades'],
    ['health', '/health', { capture: 'full' }], ['health-files', '/health?tab=files'], ['health-history', '/health?tab=history'],
    ['stats', '/stats', { capture: 'full' }], ['scrobble', '/scrobble', { capture: 'full' }], ['import', '/import'], ['requests', '/requests'],
    ['notifications', '/notifications'], ['add-series', '/add'], ['library-archived', '/library/archived'], ['scrobble-top', '/scrobble'],
    ['add-series-search', '/add?q=Mushishi'], ['import-mihon', '/import', { steps: [{ click: 'Mihon backup' }] }],
    ['settings-new', '/settings?tab=new', { rewrites: [{ match: /^\/api\/v1\/system\/status$/, apply: (b) => ({ ...b, upgradedFrom: '0.36.0' }) }], capture: 'full', note: 'Faked: upgraded from 0.36.0' }],
    ['page-conversion-setup', '/settings/page-conversion', { steps: [{ click: { label: 'Convert pages' } }, { wait: 2500 }], capture: 'full', note: 'Conversion switched on, not saved' }],
    ['notifications-stacked', '/notifications', { rewrites: FAKE.STACKED_NOTIFICATION, note: 'Faked stacked notification' }],
  ].map(([n, p, e]) => row(`pages/${n}`, p, e)),
  ...['account', 'preferences', 'reading', 'library', 'downloads', 'integrations', 'users', 'system'].map((tab) => row(`pages/settings-${tab}`, `/settings?tab=${tab}`, { capture: 'full' })),
  ...[['home', '/home'], ['library', '/library'], ['discover', '/discover'], ['series', frieren], ['reader', reader, { settleMs: 1500 }], ['stats', '/stats']].map(([n, p, e]) => row(`phone/${n}`, p, { device: 'phone', ...e })),
  ...cap('home', '/home', [
    ['continue-reading', { css: '.continue-section' }], ['next-up', { css: '.continue-tray' }], ['last-5-weeks', { css: 'section:has(h2)' }],
    ['continue-from-anime', { rail: 'Continue from the anime' }], ['recently-added', { rail: 'Recently added' }],
  ]),
  ...cap('series', frieren, [
    ['hero', { css: '.series-hero' }, { pad: 0 }], ['progress', { panel: 'Progress' }], ['anime-notice', { css: '.callout[data-tone="anime"]' }, { viewport: { width: 1000 } }],
    ['anime-coverage', { heading: 'Anime coverage' }], ['your-reading', { panel: 'Your reading' }], ['sources', { panel: 'Sources' }, { rewrites: FAKE.SOURCE_ORDER_MANUAL, note: 'Faked: Manual priority' }],
    ['sources-matching', { panel: 'Sources' }, { rewrites: MATCHING, steps: (d) => [{ wait: 1500 }, { hub: matchingEvents(d.series.frieren) }], note: 'Faked: matching paused halfway' }],
    ['next-chapter', { css: '.release-outlook' }], ['scrobbling', { rail: 'Scrobbling' }], ['related', { rail: 'Related series' }], ['more-like-this', { rail: 'More like this' }],
    ['delisted-alert', { text: '1 downloaded chapter is no longer listed', closest: '.callout' }],
    ['rating-checkpoint', { css: '.series-hint' }, { viewport: { width: 1000 }, rewrites: FAKE.RATING_CHECKPOINT, note: 'Faked: checkpoint "hooked" at a provisional 7' }],
    ['rate-hint', { css: '.series-hint' }, { viewport: { width: 1000 }, rewrites: FAKE.RATE_HINT, note: 'Faked: finished and unrated' }],
    ['archive-hint', { css: '.series-hint' }, { viewport: { width: 1000 }, rewrites: FAKE.ARCHIVE_HINT, note: 'Faked' }],
    ['near-miss', { panel: 'Sources' }, { rewrites: FAKE.NEAR_MISS, note: 'Faked "Is this it?" suggestion' }],
  ]),
  row('series/rating', frieren, { steps: [{ click: { css: '.rating-pill-word' } }, { waitFor: '.rating-panel' }], ...modal('.mantine-Popover-dropdown:has(.rating-panel)') }),
  row('series/rating-breakdown', frieren, { steps: [{ click: { css: '.rating-pill-word' } }, { waitFor: '.rating-panel' }, { click: 'Break it down' }, { waitFor: '.rating-cats' }], ...modal('.mantine-Popover-dropdown:has(.rating-panel)') }),
  row('series/torrent-download', kaguya, { rewrites: QUEUE_BUSY, note: 'Faked: a series torrent at 42%' }),
  row('series/archived-banner', (d) => `/series/${d.series.ouran}`, { viewport: { width: 1000 }, capture: { text: 'Restore to library', closest: '.callout' } }),
  row('series/link-source', frieren, { steps: [{ click: 'Link source' }, { waitFor: '.mantine-Modal-content' }, { wait: 600 }], ...modal() }),
  row('series/remove-source', frieren, { steps: [{ click: { css: '[aria-label^="Remove mapping"]' } }, { waitFor: '.mantine-Modal-content' }], ...modal() }),
  row('series/more-actions', frieren, { steps: SERIES_MORE, capture: { css: '.mantine-Menu-dropdown' } }),
  row('series/automation', frieren, { steps: [...SERIES_MORE, { click: { css: '.mantine-Menu-dropdown *', text: 'Automation' } }, { wait: 600 }], capture: { css: '.mantine-Menu-dropdown' } }),
  row('series/rating-history', frieren, { rewrites: FAKE.RATING_HISTORY, steps: [{ wait: 1000 }, { click: { label: 'Your rating over time', real: true } }, { wait: 800 }, { hover: '.series-hero-title' }], capture: { text: '8/10 so far', closest: '[data-position]' }, note: 'Faked history' }),
  row('series/archive-dialog', frieren, { rewrites: FAKE.ARCHIVE_DIALOG, steps: [...SERIES_MORE, { click: { css: '.mantine-Menu-dropdown [role=menuitem]', text: 'Archive' } }, { waitFor: '.mantine-Modal-content' }], ...modal(), note: 'Faked: unrated, with a provisional 8' }),
  row('series/compare-sources', frieren, { rewrites: FAKE.COMPARE, steps: [{ click: { label: 'More source actions' } }, { waitFor: '.mantine-Menu-dropdown' }, { click: { css: '.mantine-Menu-dropdown [role=menuitem]', text: 'Compare' } }, { waitFor: '.mantine-Modal-content' }, { wait: 2500 }, { click: { css: '.mantine-Modal-content label', text: 'Hide source names' } }, { wait: 600 }], ...modal(), note: 'Faked comparison of three sources' }),
  row('series/undo-conversion', frieren, { rewrites: FAKE.UNDO_CONVERSION, steps: [...SERIES_MORE, { click: { css: '.mantine-Menu-dropdown *', text: 'Files' } }, { wait: 500 }, { click: { css: '.mantine-Menu-dropdown *', text: 'Undo conversion' } }, { waitFor: '.mantine-Modal-content' }], ...modal(), note: 'Faked conversion history' }),
  row('series/release-search', kaguya, { rewrites: FAKE.RELEASE_SEARCH, steps: [{ click: 'Search releases' }, { waitFor: '.mantine-Modal-content' }, { wait: 1500 }], ...modal(), note: 'Faked indexer results' }),
  row('series/scanlation-groups', frieren, { rewrites: FAKE.SCANLATION_GROUPS, steps: [...SERIES_MORE, { click: { css: '.mantine-Menu-dropdown *', text: 'Automation' } }, { wait: 500 }, { click: { css: '.mantine-Menu-dropdown [role=menuitem]', text: 'Scanlation groups' } }, { waitFor: '.mantine-Modal-content' }, { wait: 1000 }], ...modal(), note: 'Faked MangaDex groups' }),
  row('chapters/table', frierenChapters, { capture: { css: 'table' } }),
  row('chapters/states', frierenChapters, { capture: { rows: { from: 'Ch. 16', to: 'Ch. 29' } }, pad: 0, note: 'Read, auto-removed, downloaded, file missing' }),
  row('chapters/delisted', frierenChapters, { capture: { rows: { from: 'Ch. 1', to: 'Ch. 3' } }, pad: 0, note: 'Ch. 2.2 is delisted' }),
  row('chapters/volumes', (d) => `/series/${d.series.kaguya}?tab=chapters`, { localStorage: { 'series-chapter-grouping': 'on', 'series-chapter-sort': 'asc' }, steps: [{ eval: () => window.scrollTo(0, document.querySelector('table').getBoundingClientRect().top + scrollY - 140) }, { wait: 600 }] }),
  row('chapters/long-series', (d) => `/series/${d.series.onePiece}?tab=chapters`),
  row('chapters/download-wanted', frierenChapters, { steps: [{ click: { label: 'More download options' } }, { waitFor: '.mantine-Menu-dropdown' }], note: 'Frieren 65 to 72 staged as wanted' }),
  { name: 'chapters/renumber', ...RENUMBER, ...modal() },
  row('chapters/edit-chapter', frierenChapters, { steps: [...SELECT_CHAPTERS([4]), ...CHAPTER_MENU('Edit chapter')], ...modal() }),
  row('chapters/tab', frierenChapters, { steps: [SCROLL_TO_CHAPTERS, { wait: 600 }] }),
  row('reader/page', reader, { settleMs: 1500 }), row('reader/bars', reader, { steps: SHOW_READER_BARS }),
  row('reader/page-bar', reader, { steps: [...SHOW_READER_BARS, { hover: '.reader-scrub-segment:nth-child(8)' }, { wait: 800 }], note: 'Hovering the page bar shows a page preview' }),
  row('reader/settings-panel', reader, { steps: OPEN_READER_SETTINGS, ...modal('.reader-settings') }),
  row('reader/settings-open', reader, { steps: OPEN_READER_SETTINGS }),
  row('reader/settings-enhance', reader, { steps: [...OPEN_READER_SETTINGS, { click: { css: '.reader-settings button, .reader-settings [role=button]', text: 'Enhance' } }, { wait: 800 }], ...modal('.reader-settings') }),
  row('reader/profile-menu', reader, { steps: [...OPEN_READER_SETTINGS, { click: { css: '.reader-settings-chip' } }, { waitFor: '.mantine-Menu-dropdown' }] }),
  row('reader/shortcuts', reader, { steps: [{ waitFor: '.reader-bar-bottom' }, { wait: 1000 }, { key: '?' }, { wait: 800 }], capture: { css: '.reader-shortcuts-panel' } }),
  row('reader/chapter-end', (d) => `/read/${d.chapters.readerLast}`, { steps: [{ waitFor: '.reader-bar-bottom' }, { wait: 1200 }, { key: 'End' }, { wait: 1200 }, { key: 'ArrowLeft' }, { wait: 1500 }] }),
  row('reader/notes', reader, { rewrites: FAKE.NOTES, settleMs: 1500, note: 'Faked notes from Maki and Rin' }),
  row('reader/notes-margin', reader, { rewrites: FAKE.NOTES, settleMs: 1500, capture: { css: '.notes-margin' }, note: 'Faked notes' }),
  row('reader/note-composer', reader, { rewrites: FAKE.NOTES, steps: [{ wait: 1200 }, { click: { css: '.notes-margin-add' } }, { waitFor: '.note-composer' }], capture: { css: '.notes-margin' } }),
  row('reader/settings-continuous', reader, { rewrites: FAKE.READER_CONTINUOUS, steps: [...OPEN_READER_SETTINGS, { wait: 600 }], ...modal('.reader-settings'), note: 'Faked: Continuous, Fit width, 900 px cap, Adaptive scrolling on' }),
  row('reader/settings-while-reading', reader, { rewrites: FAKE.READER_CONTINUOUS, steps: [...OPEN_READER_SETTINGS, { click: { css: '.reader-settings button, .reader-settings [role=button]', text: 'While reading' } }, { wait: 800 }], ...modal('.reader-settings'), note: 'Faked: Continuous with Adaptive scrolling on' }),
  ...cap('discover', '/discover', [
    ['rail', { rail: 'Based on your recent activity' }], ['side-interests', { rail: 'Another side of your library' }],
    ['readers-like-you', { rail: 'Readers like you also finished' }], ['trending', { rail: 'Trending now' }],
    ['following', { rail: 'New from creators you follow' }], ['genre-wall', { css: '.discover-genre-wall' }],
  ]),
  row('discover/detail-modal', '/discover', { steps: [{ click: { css: '.discover-card-action' } }, { waitFor: '.discover-modal-root' }, { wait: 1500 }], capture: DISCOVER_MODAL, pad: 0 }),
  row('discover/edit-layout', '/discover', { steps: [{ click: { label: 'More options' } }, { waitFor: '.mantine-Menu-dropdown' }, { click: { css: '.mantine-Menu-dropdown *', text: 'Edit layout' } }, { wait: 600 }] }),
  row('discover/show-more', '/discover', { steps: [{ click: { text: 'Show more', tag: 'button, a' } }, { wait: 1200 }] }),
  row('discover/feedback-menu', '/discover', { steps: [{ click: { css: '.discover-card-action' } }, { waitFor: '.discover-modal-root' }, { wait: 1200 }, { click: { label: 'More recommendation feedback actions' } }, { waitFor: '.mantine-Menu-dropdown' }] }),
  row('discover/taste-signals', '/discover/taste', { capture: { rail: 'What shapes your recommendations' } }),
  row('discover/manage-signals', '/discover/taste', { steps: [{ click: 'Manage signals' }, { waitFor: '.mantine-Modal-content' }, { wait: 800 }], ...modal() }),
  row('discover/hidden-everywhere', '/discover', { rewrites: FAKE.HIDDEN_EVERYWHERE, steps: [{ click: { text: 'Show more', tag: 'button, a' } }, { wait: 1200 }, { click: { label: 'More filter actions' } }, { waitFor: '[role=menu]' }, { click: 'Hidden everywhere' }, { wait: 1000 }], ...modal('.mantine-Modal-content', { last: true }), note: 'Faked: two hidden genres and a tag' }),
  row('discover/shortlist', '/discover/shortlist', { rewrites: FAKE.SHORTLIST, note: 'Faked: four saved titles' }),
  row('discover/shortlist-full', '/discover/shortlist', { rewrites: FAKE.SHORTLIST, capture: 'full' }),
  row('discover/where-next', WHERE_NEXT.path, { steps: [...WHERE_NEXT.steps.slice(0, 2), { click: 'Where next' }, { waitFor: '.where-next-rail .discover-card-action' }, { wait: 2000 }], capture: DISCOVER_MODAL, pad: 0 }),
  { name: 'discover/where-next-trail', ...WHERE_NEXT, steps: [...WHERE_NEXT.steps, ...OPEN_TRAIL], capture: { css: '.trail-grow' }, note: 'Two hops from SSS-Class Revival Hunter' },
  { name: 'discover/tag-levels', ...TAG_FILTER, ...modal('.mantine-Popover-dropdown') },
  { name: 'discover/tag-page', ...TAG_FILTER, steps: [...TAG_FILTER.steps, { click: { label: `More options for ${TAG}` } }, { waitFor: '.term-page-title' }, { wait: 900 }], ...modal('.mantine-Popover-dropdown') },
  row('discover/browse-tags', '/discover/recommended', { steps: BROWSE_TAGS, ...modal() }),
  row('discover/browse-tags-group', '/discover/recommended', { steps: [...BROWSE_TAGS, { click: { css: '[role=dialog] .tag-browser-tile' } }, { wait: 1200 }], ...modal() }),
  row('discover/glossary', '/discover?open=3954', { steps: [{ waitFor: '.discover-modal-root' }, { wait: 1500 }, { eval: () => document.querySelector('[role=dialog] .gloss-word')?.scrollIntoView({ block: 'center' }) }, { wait: 600 }, { hover: '[role=dialog] .gloss-word' }, { wait: 1200 }] }),
  row('discover/taste-top', '/discover/taste'),
  row('discover/taste-how-you-read', '/discover/taste', { steps: [{ scrollHeading: 'How you read' }, { wait: 600 }] }),
  row('activity/queue-torrent', '/activity', { rewrites: QUEUE_BUSY, capture: { css: '[role=tabpanel]' }, note: 'Faked: a torrent and two chapters in flight' }),
  row('activity/history', '/activity', { capture: { rail: 'History' } }),
  row('activity/upcoming', '/activity?tab=upcoming', { capture: { css: '[role=tabpanel]' } }),
  row('activity/dropdown', '/home', { rewrites: QUEUE_BUSY, steps: [{ click: { css: '[aria-label^="Activity"]' } }, { waitFor: '.mantine-Popover-dropdown' }], capture: { css: '.mantine-Popover-dropdown' }, note: 'Faked queue' }),
  row('activity/pause-panel', '/activity', { steps: [{ click: 'Pause downloads' }, { waitFor: '.mantine-Popover-dropdown' }], capture: { css: '.mantine-Popover-dropdown' } }),
  row('activity/history-run', '/activity', { steps: [{ click: { css: '.history-run-head' } }], capture: { rail: 'History' } }),
  ...[['running-now', 'Running now'], ['system-checks', 'System checks'], ['scheduled-jobs', 'Scheduled jobs'], ['image-cache', 'Image cache and backups']].map(([n, rail]) => row(`health/${n}`, '/health', { capture: { rail } })),
  row('health/scan-menu', '/health', { steps: [{ click: 'Scan files' }, { waitFor: '.mantine-Menu-dropdown' }], capture: { css: '.mantine-Menu-dropdown' } }),
  row('health/files-findings', '/health?tab=files', { capture: { css: '[role=tabpanel]' } }),
  row('health/running-now-watermarks', '/health', { rewrites: FAKE.WATERMARKS, capture: { rail: 'Running now' }, note: 'Faked watermark scan row' }),
  row('library/grid', '/library', { capture: { css: '.mantine-SimpleGrid-root' } }),
  row('library/table', '/library?view=table&groupBy=status'),
  row('library/filters', '/library', { steps: [{ click: 'Filters' }, { waitFor: '.library-filter-root' }], capture: { css: '.library-filter-root' } }),
  row('library/select', '/library', { steps: [{ click: { label: 'Select' } }, ...[0, 2, 3].map((nth) => ({ click: { css: '.library-card', nth } })), { wait: 600 }] }),
  row('library/top', '/library', { note: 'Grid with the summary counts and filter bar' }),
  row('home/edit-layout', '/home', { steps: [{ click: 'Edit layout' }, { wait: 600 }] }),
  row('home/new-rail', '/home', { steps: [{ click: 'Edit layout' }, { click: 'Add a rail' }, { waitFor: '.mantine-Modal-content' }], ...modal() }),
  ...cap('stats', '/stats', [['range', { css: '.stats-range-group' }], ['reading', { css: '#stats-reading' }], ['progress', { css: '#stats-progress' }]]),
  row('stats/rewind', '/stats', { steps: [{ click: 'Play Rewind' }, { waitFor: '.rewind-overlay' }, { wait: 2500 }] }),
  ...SETTINGS_SECTIONS.map((id) => ({ name: `settings/${id}`, ...settings(id) })),
  ...[
    ['api-keys-list', 'api-keys', FAKE.API_KEYS, 'Faked keys, one revoked'], ['updates-desktop', 'updates', FAKE.UPDATE_DESKTOP, 'Faked: Windows app, update ready'],
    ['updates-docker', 'updates', FAKE.UPDATE_DOCKER, 'Faked: Docker, update available'], ['opds-on', 'opds', FAKE.OPDS, 'Faked: OPDS and Komga on'],
    ['koreader-sync-on', 'koreader-sync', FAKE.OPDS, 'Faked: OPDS on'], ['kavita-connected', 'kavita', FAKE.KAVITA, 'Faked Kavita connection'],
    ['kavita-sync', 'kavita-sync', [...FAKE.KAVITA_SYNC, ...FAKE.KAVITA], 'Faked Kavita reading'],
    ['page-conversion-running', 'page-conversion', FAKE.PAGE_CONVERSION_RUNNING, 'Faked: library pass running'],
    ['upscaling', 'upscaling', FAKE.UPSCALING_DONE, 'Faked: setup ran on an Intel Arc'], ['watermarks', 'watermarks', FAKE.WATERMARKS, 'Faked: scan partway through'],
    ['logs', 'logs', FAKE.LOGS, undefined], ['upgrade-read-chapters', 'upgrades', FAKE.UPGRADES_UNREAD_ONLY, 'Faked: Read chapters skipped'],
  ].map(([name, id, rewrites, note]) => ({ name: `settings/${name}`, ...settings(id), rewrites, ...(note ? { note } : {}) })),
  row('settings/notification-editor', '/settings?s=notifications', { viewport: { height: 1500 }, steps: [{ wait: 1500 }, { click: 'Add connection' }, { waitFor: '.mantine-Modal-content' }], ...modal() }),
  row('settings/user-editor', '/settings?s=users', { viewport: { height: 1500 }, steps: [{ wait: 1500 }, { click: 'Add user' }, { waitFor: '.mantine-Modal-content' }], ...modal() }),
  row('settings/manage-sources', '/settings?s=sources', { steps: [{ wait: 1500 }, { click: 'Manage sources' }, { waitFor: '.mantine-Modal-content' }, { wait: 800 }], ...modal() }),
  row('settings/manage-sources-flaresolverr', '/settings?s=sources', { steps: [{ wait: 1500 }, { click: 'Manage sources' }, { waitFor: '.mantine-Modal-content' }, { type: 'Flame', into: '[aria-label="Search sources"]' }, { wait: 800 }], ...modal() }),
  row('settings/custom-source-wizard', '/settings?s=sources', { steps: [{ wait: 1500 }, { click: 'Manage sources' }, { waitFor: '.mantine-Modal-content' }, { click: 'Add source' }, { click: 'Set up a site' }, { wait: 800 }], ...modal('.mantine-Modal-content', { last: true }) }),
  row('settings/quality-profile', '/settings?s=profiles', { steps: [{ wait: 1500 }, { click: { css: '#setting-profiles button, #setting-profiles [role=button]', text: 'Best copy' } }, { wait: 800 }], capture: { css: '#setting-profiles' } }),
  row('settings/recycle-bin-window', '/settings?s=recycle-bin', { rewrites: FAKE.RECYCLE_BIN, steps: [{ wait: 1500 }, { click: 'Open recycle bin' }, { waitFor: '.mantine-Modal-content' }, { wait: 600 }], ...modal(), note: 'Faked bin contents' }),
  row('settings/two-factor-setup', '/settings?s=sign-in', { rewrites: FAKE.TWO_FACTOR, steps: [{ wait: 1500 }, { click: { css: '#setting-sign-in button[aria-expanded]', text: 'Two-factor authentication' } }, { wait: 800 }, { click: { css: '#setting-sign-in button', text: 'Set up' } }, { wait: 1200 }], capture: { css: '#setting-sign-in' }, note: 'Faked setup key' }),
  row('settings/log-viewer', '/settings?s=logs', { rewrites: FAKE.LOGS, steps: LOG_VIEWER_STEPS, ...modal(), note: 'Faked log lines' }),
  row('settings/chapter-title-format', '/settings?s=naming', { steps: [{ wait: 1500 }, { type: '<Vol. {Chapter Volume} >Ch. {Chapter Number}< - {Chapter Title}>', into: '#setting-chapter-title-format input' }, { wait: 1500 }], capture: { css: '#setting-naming' } }),
  ...['', '-measured', '-models', '-finish'].map((suffix, nexts) => ({ name: `settings/upscaling-setup${suffix}`, ...UPSCALING_WIZARD, steps: [...UPSCALING_WIZARD.steps, ...Array.from({ length: nexts }, () => WIZARD_NEXT).flat()] })),
  row('first-run/setup-guide', '/home', { rewrites: FAKE.SETUP_GUIDE, steps: [{ waitFor: '.setup-modal' }, { wait: 800 }] }),
  ...['Library', 'Downloads', 'Connections'].map((step) => row(`first-run/setup-${step.toLowerCase()}`, '/home', { rewrites: FAKE.SETUP_GUIDE, steps: [{ waitFor: '.setup-modal' }, { click: { css: '.setup-rail *', text: step } }, { wait: 1000 }] })),
  row('first-run/metadata-gate', '/home', { rewrites: FAKE.METADATA_GATE, settleMs: 1500, note: 'Faked: catalogue still downloading' }),
  row('first-run/create-account', '/', { signedOut: true, rewrites: FAKE.FIRST_ACCOUNT, settleMs: 1500, note: 'Faked: a fresh install' }),
  row('first-run/sign-in', '/login', { signedOut: true, settleMs: 1500 }),
  row('import/scan', '/import', { rewrites: FAKE.IMPORT, steps: IMPORT_SCAN_STEPS, capture: 'full', note: 'Faked scan of eight folders' }),
  row('import/preview', '/import', { rewrites: FAKE.IMPORT, steps: [...IMPORT_SCAN_STEPS, { click: { css: 'button', text: 'Preview' } }, { waitFor: '.mantine-Modal-content' }, { wait: 1500 }], ...modal(), note: 'Faked import plan' }),
  row('import/recent', '/import', { rewrites: FAKE.IMPORT, capture: { rail: 'Recent imports' }, note: 'Faked batches' }),
  row('import/mihon-review', '/import', { rewrites: FAKE.MIHON, steps: [{ click: 'Mihon backup' }, { upload: fileURLToPath(new URL('./fixtures/backup.tachibk', import.meta.url)), into: 'input[type=file]' }, { wait: 500 }, { click: { css: 'button', text: 'Read backup' } }, { wait: 2500 }], capture: 'full', note: 'Faked backup contents' }),
  row('notifications/stacked', '/home', { rewrites: FAKE.STACKED_NOTIFICATION, steps: [{ click: { css: '.notification-bell' } }, { waitFor: '.inbox-row' }, { wait: 600 }], ...modal('.mantine-Popover-dropdown'), note: 'Faked: three downloads stacked into one notification' }),
  { name: 'release/upscaling-setup', ...UPSCALING_WIZARD, steps: [...UPSCALING_WIZARD.steps, ...WIZARD_NEXT, ...WIZARD_NEXT], capture: 'viewport' },
  row('release/accessibility', '/settings?tab=preferences', { steps: [{ wait: 1200 }, { eval: () => { const el = document.querySelector('#setting-accessibility'); if (el) window.scrollTo(0, el.getBoundingClientRect().top + scrollY - 100) } }, { wait: 800 }] }),
  row('release/log-viewer', '/settings?s=logs', { rewrites: FAKE.LOGS, steps: LOG_VIEWER_STEPS, note: 'Faked log lines' }),
  row('release/reader-continuous', reader, { rewrites: FAKE.READER_CONTINUOUS, steps: [...OPEN_READER_SETTINGS, { wait: 800 }], note: 'Faked: Continuous, Fit width, 900 px cap' }),
  { name: 'release/where-next', ...WHERE_NEXT, steps: [...WHERE_NEXT.steps, ...OPEN_TRAIL], note: 'Two hops from SSS-Class Revival Hunter, trail open' },
  { name: 'release/renumber', ...RENUMBER },
]
