import type { MessageDescriptor } from '@lingui/core'
import { msg, plural, t } from '@lingui/core/macro'
import type { NeedsYouAction, NeedsYouArea, NeedsYouEntry, NeedsYouKind } from '../../api/needsYou'
import { queueErrorMessage, queueFailureKeyLabel } from '../../api/queue'
import { chapterLabel, formatBytes, formatDecimal, formatList, formatRecentDate, formatTime, formatDateTime } from '../../format'
import {
  IconAlertTriangle,
  IconArchive,
  IconBell,
  IconBook,
  IconClock,
  IconCloudDownload,
  IconDatabase,
  IconDownload,
  IconFileImport,
  IconFileOff,
  IconFileUnknown,
  IconFolder,
  IconGhost,
  IconGraphicsCard,
  IconLinkOff,
  IconLock,
  IconPlayerPause,
  IconPlugConnected,
  IconPuzzle,
  IconRefresh,
  IconSend,
  IconServer,
  IconShieldLock,
  IconTool,
  IconUserQuestion,
  IconWorld,
  type Icon,
} from '../../lib/icons'
import { linkLabel } from './links'

/** What the words need from the page: how it names a source, and the active language. */
export interface NeedsYouWords {
  source: (name: string) => string
  render: (message: MessageDescriptor) => string
  /** Health opens for an admin only, though one of its entries is for whoever manages sources. */
  admin: boolean
}

type Context = NeedsYouWords & { now: number }

export interface NeedsYouButton {
  label: string
  action: NeedsYouAction
  /** Takes something away, so a question comes first. */
  asks: boolean
}

export interface NeedsYouText {
  icon: Icon
  tone: 'danger' | 'warn' | 'neutral'
  /** What is wrong, in one sentence with its name in it. */
  title: string
  /** What follows from it, or since when. */
  reason: string | null
  /** At most three words, for the top bar. */
  short: string
  /** Drawn with the covers of its series in place of the icon: it is about them, not about a service or a folder. */
  covers: boolean
  buttons: NeedsYouButton[]
}

/** The words of one kind. `main` names the first button where the place it opens doesn't say enough. */
interface Words {
  icon: Icon
  title: string
  reason?: string | null
  short: MessageDescriptor
  main?: string
  covers?: boolean
}

const AREA_PAGES: Record<NeedsYouArea, string> = {
  activity: '/activity',
  import: '/import',
  requests: '/requests',
  health: '/health',
  scrobble: '/scrobble',
}

/** The page of an area, or null when this reader can't open it. */
export function areaPage(area: string, admin: boolean): string | null {
  if (area === 'health' && !admin) return null
  return Object.hasOwn(AREA_PAGES, area) ? AREA_PAGES[area as NeedsYouArea] : '/activity'
}

const DAY_MS = 86_400_000
const GIB = 1024 ** 3

const text = (value: unknown): string | null => (typeof value === 'string' && value !== '' ? value : null)
const number = (value: unknown): number | null => (typeof value === 'number' && Number.isFinite(value) ? value : null)
const record = (value: unknown): Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Record<string, unknown>) : {}

/** "14:20", with the day once it is another one. */
function clock(at: Date, now: number): string {
  return at.toDateString() === new Date(now).toDateString() ? formatTime(at) : formatDateTime(at)
}

/** The series and titles it names, and how many more there are. */
function names(entry: NeedsYouEntry, total = entry.count): string | null {
  const titles = entry.examples.map((example) => example.title).filter(Boolean)
  if (titles.length === 0) return null
  const more = total - titles.length
  return formatList(more > 0 ? [...titles, plural(more, { one: '# more', other: '# more' })] : titles)
}

const since = (entry: NeedsYouEntry): string | null => {
  if (!entry.since) return null
  const date = formatRecentDate(entry.since)
  return date ? t`Since ${date}` : null
}

/** "Berserk, Ch. 12" for one, "12 chapters of 3 series" for several. */
function downloads(entry: NeedsYouEntry): string {
  const { count, facts } = entry
  const title = entry.examples[0]?.title
  if (count === 1) {
    const chapter = number(facts.chapter)
    const which = text(facts.release) ?? (chapter === null ? null : chapterLabel(chapter, number(facts.volume)))
    // A release mostly starts with the name of its series.
    if (title && which?.toLowerCase().startsWith(title.toLowerCase())) return which
    if (title && which) return t`${title}, ${which}`
    return title ?? which ?? t`1 download`
  }
  const series = number(facts.series) ?? 0
  if (facts.releases === true) {
    if (series === 1 && title) return plural(count, { one: `# release of ${title}`, other: `# releases of ${title}` })
    return plural(count, { one: '# release', other: '# releases' })
  }
  const chapters = plural(count, { one: '# chapter', other: '# chapters' })
  if (series === 1 && title) return t`${chapters} of ${title}`
  if (series > 1) return plural(series, { one: `${chapters} of # series`, other: `${chapters} of # series` })
  return chapters
}

/** Why the download failed, in the queue's own words. */
function failure(entry: NeedsYouEntry, words: Context): string | null {
  const key = text(entry.facts.reason)
  if (!key) return entry.detail
  // The queue promises another try there, and these have none left.
  if (key === 'error.download.unexpected' && !entry.retryAt) return entry.detail
  if (entry.count > 1) {
    const label = queueFailureKeyLabel(key, words.render)
    return label === key ? entry.detail : label
  }
  return queueErrorMessage(
    { errorKey: key, errorParams: record(entry.facts.params) as Record<string, string>, errorMessage: entry.detail },
    words.render,
  )
}

/** The downloads it is about, then why they failed when the title doesn't say so. */
function downloadsAndWhy(entry: NeedsYouEntry, words: Context): string {
  const what = downloads(entry)
  const why = failure(entry, words)
  return why ? t`${what}: ${why}` : what
}

/** One failed cause, by `facts.cause`. A cause from a newer server reads as `unknown`. */
type Cause = (entry: NeedsYouEntry, source: string, words: Context) => Words

const retryLabel = (entry: NeedsYouEntry) =>
  entry.count === 1
    ? t`Retry`
    : entry.facts.releases === true
      ? plural(entry.count, { one: 'Retry # release', other: 'Retry # releases' })
      : plural(entry.count, { one: 'Retry # chapter', other: 'Retry # chapters' })

const unknownCause: Cause = (entry) => {
  const what = downloads(entry)
  const { detail } = entry
  return {
    icon: IconDownload,
    title: plural(entry.count, { one: '# download failed', other: '# downloads failed' }),
    reason: detail ? t`${what}: ${detail}` : what,
    short: msg`Downloads failed`,
  }
}

export const CAUSES: Record<string, Cause> = {
  challengeWanted: (entry, source) => ({
    icon: IconShieldLock,
    title: t`${source} wants a browser check`,
    reason: downloads(entry),
    short: msg`Browser check wanted`,
    main: t`Set up FlareSolverr`,
  }),
  challengeDown: (entry) => ({
    icon: IconShieldLock,
    title: t`FlareSolverr doesn't answer`,
    reason: downloads(entry),
    short: msg`FlareSolverr is down`,
    main: t`Check FlareSolverr`,
  }),
  challengeRefused: (entry, source) => ({
    icon: IconShieldLock,
    title: t`${source} refused the browser check`,
    reason: downloads(entry),
    short: msg`Browser check refused`,
  }),
  proxy: (entry, source) => ({
    icon: IconServer,
    title: t`The proxy for ${source} doesn't answer`,
    reason: downloads(entry),
    short: msg`Proxy is down`,
  }),
  cantWrite: (entry) => {
    const path = text(entry.facts.path)
    const folders = number(entry.facts.folders) ?? 1
    return {
      icon: IconFolder,
      title: path
        ? t`Maki can't write to ${path}`
        : plural(folders, { 1: `Maki can't write to a library folder`, other: `Maki can't write to # library folders` }),
      reason: downloads(entry),
      short: msg`Folder not writable`,
    }
  },
  upgradeBlocked: (entry, _source, words) => ({
    icon: IconFolder,
    title: plural(entry.count, {
      1: `The better copy couldn't be put in place`,
      other: `# better copies couldn't be put in place`,
    }),
    reason: downloadsAndWhy(entry, words),
    short: msg`Upgrade blocked`,
  }),
  needsPurchase: (entry, source) => ({
    icon: IconLock,
    title: plural(entry.count, { 1: `${source} wants this chapter bought`, other: `${source} wants these chapters bought` }),
    reason: downloads(entry),
    short: msg`Chapters not bought`,
    covers: true,
  }),
  earlyAccess: (entry, source) => ({
    icon: IconLock,
    title: plural(entry.count, {
      1: `${source} has this chapter in early access`,
      other: `${source} has these chapters in early access`,
    }),
    reason: downloads(entry),
    short: msg`Early access`,
    covers: true,
  }),
  notDelivered: (entry, source, words) => ({
    icon: IconCloudDownload,
    title: t`${source} didn't deliver`,
    reason: downloadsAndWhy(entry, words),
    short: msg`Downloads failed`,
  }),
  noSource: (entry, _source, words) => ({
    icon: IconLinkOff,
    title: plural(entry.count, { 1: 'No source has this chapter', other: 'No source has these chapters' }),
    reason: entry.facts.reason === 'error.download.noMoreSources' ? downloads(entry) : downloadsAndWhy(entry, words),
    short: msg`Chapters without source`,
    covers: true,
  }),
  torrentStuck: (entry, _source, words) => ({
    icon: IconDownload,
    title:
      entry.facts.reason === 'error.download.torrentRemoved' || entry.facts.reason === 'error.download.torrentMissing'
        ? plural(entry.count, {
            1: 'The torrent is not in the download client',
            other: '# torrents are not in the download client',
          })
        : plural(entry.count, { 1: `The torrent doesn't move`, other: `# torrents don't move` }),
    reason: downloadsAndWhy(entry, words),
    short: msg`Torrent is stuck`,
    covers: true,
  }),
  clientProblem: (entry, _source, words) => {
    const client = text(entry.facts.client) ?? t`The download client`
    return {
      icon: IconPlugConnected,
      title: t`${client} reports a problem`,
      reason: downloadsAndWhy(entry, words),
      short: msg`Download client problem`,
    }
  },
  filesDiffer: (entry, _source, words) => ({
    icon: IconFileUnknown,
    title: t`The files don't match the series`,
    reason: downloadsAndWhy(entry, words),
    short: msg`Files don't match`,
    covers: true,
  }),
  releaseUnusable: (entry, _source, words) => ({
    icon: IconFileOff,
    title: plural(entry.count, { 1: `This release can't be used`, other: `# releases can't be used` }),
    reason: downloadsAndWhy(entry, words),
    short: msg`Release not usable`,
    covers: true,
  }),
  gone: (entry) => ({
    icon: IconGhost,
    title: plural(entry.count, { 1: 'This chapter is gone', other: 'These chapters are gone' }),
    reason: downloads(entry),
    short: msg`Chapters are gone`,
    covers: true,
  }),
  repair: (entry) => ({
    icon: IconTool,
    title: t`A repair waits for you`,
    reason: downloads(entry),
    short: msg`Repair waits`,
  }),
  waiting: (entry, source, words) => {
    const at = entry.retryAt ? new Date(entry.retryAt) : null
    const time = at && at.getTime() > words.now ? clock(at, words.now) : null
    return {
      icon: IconClock,
      title: time ? t`${source}: Maki tries again at ${time}` : t`${source}: Maki tries again soon`,
      reason: downloadsAndWhy({ ...entry, facts: { ...entry.facts, params: { source } } }, words),
      short: msg`Tries again`,
    }
  },
  unknown: unknownCause,
}

/** A health check, by its message key. The check's own sentence is the server's, so this only names what it is about. */
function check(entry: NeedsYouEntry): Words {
  const params = record(entry.facts.params)
  const service = text(params.service) ?? text(params.name) ?? text(params.source) ?? text(entry.facts.check) ?? ''
  const started = since(entry)
  switch (text(entry.facts.reason)) {
    case 'health.check.connectionFailed':
      return { icon: IconPlugConnected, title: t`${service} doesn't answer`, reason: started, short: msg`Service is down` }
    case 'health.check.notConfigured':
      return {
        icon: IconPlugConnected,
        title: t`${service} isn't set up`,
        reason: t`A source or a feature that is on needs it.`,
        short: msg`Service not set up`,
      }
    case 'health.check.incompleteConfig':
      return { icon: IconPlugConnected, title: t`${service} is only half set up`, reason: started, short: msg`Service half set up` }
    case 'health.check.kavitaAccountGone':
      return {
        icon: IconPlugConnected,
        title: t`Kavita's reading counts for nobody`,
        reason: t`The account chosen for it was deleted or disabled.`,
        short: msg`No Kavita account`,
      }
    case 'health.check.notificationFailing':
      return { icon: IconBell, title: t`Notifications to ${service} don't arrive`, reason: started, short: msg`Notifications don't arrive` }
    case 'health.check.suwayomiSourceMissing':
      return { icon: IconPuzzle, title: t`${service} is gone from Suwayomi`, reason: started, short: msg`Suwayomi source gone` }
    case 'health.check.customSourceSample':
      return { icon: IconWorld, title: t`${service} needs a new sample series`, reason: started, short: msg`Source needs a look` }
    case 'health.check.customSourceFailing':
      return {
        icon: IconWorld,
        title: t`${service} no longer lists its sample series`,
        reason: text(params.reason) ?? started,
        short: msg`Source needs a look`,
      }
    case 'health.check.customSourceInvalid':
      return { icon: IconWorld, title: t`Maki can't read the definition of ${service}`, reason: started, short: msg`Source needs a look` }
    case 'health.check.databaseNewer':
      return {
        icon: IconDatabase,
        title: t`A newer Maki wrote this database`,
        reason: t`Update Maki again, or restore the backup from before the update.`,
        short: msg`Database too new`,
      }
    case 'health.check.migrationFailed':
    case 'health.check.migrationFailedDetail':
      return { icon: IconDatabase, title: t`An update of the database failed`, reason: text(params.error) ?? started, short: msg`Database update failed` }
    case 'health.check.diagnosticsUnavailable':
      return { icon: IconDatabase, title: t`The database didn't answer the last check`, reason: started, short: msg`Database check failed` }
    case 'health.check.noBackup':
      return { icon: IconArchive, title: t`There is no backup yet`, reason: started, short: msg`No backup yet` }
    case 'health.check.lastBackup': {
      const at = text(params.at)
      const date = at ? formatRecentDate(at) : ''
      return {
        icon: IconArchive,
        title: date ? t`The last backup is from ${date}` : t`The last backup is old`,
        reason: started,
        short: msg`Backup is old`,
      }
    }
    case 'health.check.backupUnreadable':
      return { icon: IconArchive, title: t`Maki can't read the backup folder`, reason: started, short: msg`Backups unreadable` }
    case 'health.check.notWritable': {
      const path = text(params.path) ?? service
      return { icon: IconFolder, title: t`Maki can't write to ${path}`, reason: started, short: msg`Folder not writable` }
    }
    case 'health.check.repairStagingUnreadable':
      return { icon: IconFolder, title: t`Maki can't read its repair folder`, reason: started, short: msg`Repair folder unreadable` }
    case 'health.check.diskUnavailable':
      return { icon: IconServer, title: t`Maki can't tell how full a disk is`, reason: started, short: msg`Disk not readable` }
    case 'health.check.configOnShare':
      return {
        icon: IconServer,
        title: t`The config folder is on a network share`,
        reason: t`SQLite is not reliable on NFS or SMB, and the database can be damaged. Move the folder to a local disk.`,
        short: msg`Config on a network share`,
      }
    case 'health.check.browserFailed':
      return {
        icon: IconWorld,
        title: t`The browser some sources need couldn't be installed`,
        reason: started,
        short: msg`Browser not installed`,
      }
    case 'health.check.schedulerPaused':
      return { icon: IconClock, title: t`Scheduled work is paused`, reason: started, short: msg`Schedule is paused` }
    case 'health.check.libraryUnavailable':
      return { icon: IconBook, title: t`The library check didn't finish`, reason: started, short: msg`Library check failed` }
    case 'health.check.upscalerRuntimeFailed':
    case 'health.check.upscalerGpuUnusable':
    case 'health.check.upscalerFallback':
      return {
        icon: IconGraphicsCard,
        title: t`Upscaling can't use the graphics card`,
        reason: t`Pages are upscaled on the CPU, which takes longer.`,
        short: msg`Upscaling is slow`,
      }
    case 'health.issue.dumpMissing':
      return { icon: IconDatabase, title: t`The series database isn't downloaded yet`, reason: started, short: msg`Series database missing` }
    case 'health.issue.dumpDamaged':
      return {
        icon: IconDatabase,
        title: t`The series database is damaged`,
        reason: t`Search and adding series can fail until it is downloaded again.`,
        short: msg`Series database damaged`,
      }
    case 'health.issue.dumpStale': {
      const at = text(params.at)
      const date = at ? formatRecentDate(at) : ''
      return {
        icon: IconDatabase,
        title: t`The series database is out of date`,
        reason: date ? t`Last refreshed ${date}` : started,
        short: msg`Series database old`,
      }
    }
    default:
      return {
        icon: IconAlertTriangle,
        title: service && entry.kind !== 'check-failed' ? t`${service} needs a look` : t`A health check needs a look`,
        reason: started,
        short: msg`Health check failed`,
      }
  }
}

/** The contents are broken, as against a file that is only in the wrong place or badly named. */
const DAMAGED = new Set(['empty', 'corrupt', 'unreadable', 'noPages', 'damagedImage'])

const PROBLEMS: Record<string, (count: number) => string> = {
  missing: (n) => plural(n, { one: '# file is missing', other: '# files are missing' }),
  empty: (n) => plural(n, { one: '# file is empty', other: '# files are empty' }),
  corrupt: (n) => plural(n, { one: `# file can't be opened`, other: `# files can't be opened` }),
  unreadable: (n) => plural(n, { one: `# file can't be read`, other: `# files can't be read` }),
  noPages: (n) => plural(n, { one: '# file has no pages', other: '# files have no pages' }),
  damagedImage: (n) => plural(n, { one: '# file has damaged pages', other: '# files have damaged pages' }),
  unlinked: (n) => plural(n, { one: '# file belongs to no chapter', other: '# files belong to no chapter' }),
  sizeMismatch: (n) => plural(n, { one: '# file changed on disk', other: '# files changed on disk' }),
  ambiguousNames: (n) => plural(n, { one: '# file has page names in no clear order', other: '# files have page names in no clear order' }),
}

const REPAIRS: Record<string, (count: number, title: string | undefined) => string> = {
  repair: (n, title) => (n === 1 && title ? t`A repair of ${title} failed` : plural(n, { one: '# repair failed', other: '# repairs failed' })),
  delete: (n, title) =>
    n === 1 && title ? t`Deleting a file of ${title} failed` : plural(n, { one: `# file couldn't be deleted`, other: `# files couldn't be deleted` }),
  relink: (n, title) =>
    n === 1 && title ? t`Linking a file to ${title} failed` : plural(n, { one: `# file couldn't be linked`, other: `# files couldn't be linked` }),
}

const tracker = (entry: NeedsYouEntry) => text(entry.facts.name) ?? text(entry.facts.tracker) ?? t`The tracker`

export const KINDS: Record<NeedsYouKind, (entry: NeedsYouEntry, words: Context) => Words> = {
  'download-failed': (entry, words) => {
    const key = text(entry.facts.source)
    // "?" is a row whose source was never found.
    const source = key === null || key === '?' ? t`The source` : words.source(key)
    const cause = text(entry.facts.cause)
    return (cause !== null && Object.hasOwn(CAUSES, cause) ? CAUSES[cause] : unknownCause)(entry, source, words)
  },
  'import-waiting': (entry) => {
    const title = entry.examples[0]?.title
    return {
      icon: IconFileImport,
      title:
        entry.count === 1 && title
          ? t`A download of ${title} waits for your decision`
          : plural(entry.count, { one: '# finished download waits for your decision', other: '# finished downloads wait for your decision' }),
      reason: entry.count === 1 ? text(entry.facts.release) : names(entry, 0),
      short: msg`Import waits`,
      covers: true,
      main:
        entry.count === 1 ? t`Look at the files` : plural(entry.count, { one: 'Look at # download', other: 'Look at # downloads' }),
    }
  },
  'downloads-paused': (entry, words) => {
    const title = entry.examples[0]?.title
    const key = text(entry.facts.source)
    const source = key ? words.source(key) : ''
    return {
      icon: IconPlayerPause,
      title:
        entry.facts.scope === 'source' && source
          ? t`Downloads from ${source} are paused`
          : entry.facts.scope === 'series' && title
            ? t`Downloads of ${title} are paused`
            : t`Downloads are paused`,
      reason: plural(entry.count, { one: '# download waits until you resume', other: '# downloads wait until you resume' }),
      short: msg`Downloads are paused`,
    }
  },
  'disk-full': (entry) => {
    const path = text(entry.facts.path) ?? ''
    const free = formatBytes(number(entry.facts.freeBytes))
    const wanted = formatBytes(number(entry.facts.minFreeBytes))
    return {
      icon: IconServer,
      title: t`${path} has no room for more downloads`,
      reason: plural(entry.count, {
        one: `# download waits: ${free} free, ${wanted} wanted`,
        other: `# downloads wait: ${free} free, ${wanted} wanted`,
      }),
      short: msg`Disk is full`,
    }
  },
  'torrent-error': (entry) => {
    const release = text(entry.facts.release) ?? entry.examples[0]?.title
    return {
      icon: IconPlugConnected,
      title:
        entry.count === 1 && release
          ? t`The download client has a problem with ${release}`
          : plural(entry.count, {
              one: 'The download client has a problem with # torrent',
              other: 'The download client has a problem with # torrents',
            }),
      reason: entry.detail ?? names(entry, 0),
      short: msg`Torrent problem`,
    }
  },
  'drop-folder-pending': (entry) => {
    const files = Array.isArray(entry.facts.files) ? entry.facts.files.filter((f): f is string => typeof f === 'string') : []
    const more = entry.count - files.length
    const listed = more > 0 ? [...files, plural(more, { one: '# more', other: '# more' })] : files
    const { count } = entry
    return {
      icon: IconFolder,
      title:
        entry.facts.reason === 'unmatched'
          ? plural(count, { one: '# comic in the drop folder fits no series', other: '# comics in the drop folder fit no series' })
          : entry.facts.reason === 'ambiguous'
            ? plural(count, { one: '# comic in the drop folder fits several series', other: '# comics in the drop folder fit several series' })
            : entry.facts.reason === 'failed'
              ? plural(count, { one: `# comic in the drop folder couldn't be imported`, other: `# comics in the drop folder couldn't be imported` })
              : plural(count, { one: '# comic waits in the drop folder', other: '# comics wait in the drop folder' }),
      reason: files.length > 0 ? formatList(listed) : text(entry.facts.problem),
      short: msg`Drop folder waits`,
      main: plural(count, { 1: 'Look at the file', other: 'Look at # files' }),
    }
  },
  'drop-folder-offline': (entry) => {
    const path = text(entry.facts.path)
    return {
      icon: IconFolder,
      title: path ? t`The drop folder ${path} is offline` : t`The drop folder is offline`,
      reason: entry.detail ?? since(entry),
      short: msg`Drop folder offline`,
    }
  },
  'series-request': (entry) => {
    const title = entry.examples[0]?.title
    return {
      icon: IconSend,
      title:
        entry.count === 1 && title
          ? t`Someone asks for ${title}`
          : plural(entry.count, { one: '# request waits for an answer', other: '# requests wait for an answer' }),
      reason: entry.count === 1 ? since(entry) : names(entry),
      short: msg`Requests wait`,
      covers: true,
      main: plural(entry.count, { 1: 'Answer the request', other: 'Answer # requests' }),
    }
  },
  'folder-offline': (entry) => {
    const path = text(entry.facts.path) ?? ''
    return {
      icon: IconFolder,
      title: entry.facts.reason === 'notWritable' ? t`Maki can't write to ${path}` : t`The folder ${path} is offline`,
      reason: entry.count > 0 ? plural(entry.count, { one: '# download waits for it', other: '# downloads wait for it' }) : since(entry),
      short: entry.facts.reason === 'notWritable' ? msg`Folder not writable` : msg`Library folder offline`,
    }
  },
  'disk-low': (entry) => {
    const params = record(entry.facts.params)
    const drive = text(params.drive) ?? ''
    const gib = number(params.gib)
    const percent = number(params.percent)
    const free = gib === null ? null : formatBytes(gib * GIB)
    const share = percent === null ? null : formatDecimal(percent)
    return {
      icon: IconServer,
      title: t`The disk ${drive} is almost full`,
      reason: free === null ? since(entry) : share === null ? t`${free} free` : t`${free} free, ${share}% of it`,
      short: msg`Disk almost full`,
    }
  },
  'connection-down': check,
  'check-failed': check,
  'series-no-source': (entry) => {
    const title = entry.examples[0]?.title
    return {
      icon: IconLinkOff,
      title: entry.count === 1 && title ? t`${title} has no source` : plural(entry.count, { one: '# series has no source', other: '# series have no source' }),
      reason: entry.count === 1 ? t`New chapters can't be found for it.` : names(entry),
      short: msg`Series without source`,
      covers: true,
    }
  },
  'source-failing': (entry, words) => {
    const key = text(entry.facts.source)
    const source = key ? words.source(key) : t`The source`
    const days = entry.since ? Math.floor((words.now - new Date(entry.since).getTime()) / DAY_MS) : 0
    const series = plural(entry.count, { one: '# series is behind', other: '# series are behind' })
    const { detail } = entry
    return {
      icon: IconCloudDownload,
      title:
        days > 0
          ? plural(days, { one: `${source} hasn't listed chapters for # day`, other: `${source} hasn't listed chapters for # days` })
          : t`${source} doesn't list chapters`,
      reason: detail ? t`${series}: ${detail}` : series,
      short: msg`Source not answering`,
    }
  },
  'file-problem': (entry) => {
    const problem = text(entry.facts.problem)
    return {
      icon: IconFileOff,
      title:
        problem !== null && Object.hasOwn(PROBLEMS, problem)
          ? PROBLEMS[problem](entry.count)
          : plural(entry.count, { one: '# file needs a look', other: '# files need a look' }),
      reason: names(entry, 0) ?? since(entry),
      short:
        problem === 'missing' ? msg`Files are missing` : problem && DAMAGED.has(problem) ? msg`Files are damaged` : msg`Files need a look`,
      covers: true,
      main: plural(entry.count, { 1: 'Look at the file', other: 'Look at # files' }),
    }
  },
  'repair-review': (entry) => {
    const title = entry.examples[0]?.title
    return {
      icon: IconTool,
      title:
        entry.count === 1 && title
          ? t`A repair of ${title} waits for your decision`
          : plural(entry.count, { one: '# repair waits for your decision', other: '# repairs wait for your decision' }),
      reason: entry.count === 1 ? since(entry) : names(entry, 0),
      short: msg`Repair waits`,
      covers: true,
      main: plural(entry.count, { 1: 'Look at the repair', other: 'Look at # repairs' }),
    }
  },
  'repair-failed': (entry) => {
    const operation = text(entry.facts.operation) ?? 'repair'
    const title = entry.examples[0]?.title
    return {
      icon: IconTool,
      title: (Object.hasOwn(REPAIRS, operation) ? REPAIRS[operation] : REPAIRS.repair)(entry.count, title),
      reason: entry.detail ?? since(entry),
      short: msg`Repair failed`,
      covers: true,
    }
  },
  'tracker-signed-out': (entry) => {
    const name = tracker(entry)
    return {
      icon: IconPlugConnected,
      title: t`${name} signed you out`,
      reason: t`Your progress isn't sent there until you sign in again.`,
      short: msg`Tracker signed out`,
    }
  },
  'tracker-writes-failing': (entry) => {
    const name = tracker(entry)
    return {
      icon: IconRefresh,
      title: plural(entry.count, { one: `${name} refused the progress of # series`, other: `${name} refused the progress of # series` }),
      reason: entry.detail ?? names(entry),
      short: msg`Tracker refuses progress`,
    }
  },
  'tracker-entry-gone': (entry) => {
    const name = tracker(entry)
    const title = entry.examples[0]?.title
    return {
      icon: IconUserQuestion,
      title:
        entry.count === 1 && title
          ? t`${name} no longer has ${title}`
          : plural(entry.count, { one: `${name} no longer has # series`, other: `${name} no longer has # series` }),
      reason: entry.count === 1 ? t`Its progress isn't sent until you match it again.` : names(entry),
      short: msg`Tracker entry gone`,
      covers: true,
    }
  },
  'tracker-no-match': (entry) => {
    const name = tracker(entry)
    return {
      icon: IconUserQuestion,
      title: plural(entry.count, { one: `# series found no match on ${name}`, other: `# series found no match on ${name}` }),
      reason: names(entry),
      short: msg`Series not matched`,
      main: plural(entry.count, { 1: 'Match the series', other: 'Match # series' }),
    }
  },
  'kavita-down': (entry) =>
    text(entry.facts.reason) === 'health.check.kavitaAccountGone'
      ? check(entry)
      : {
          ...check(entry),
          reason: t`What is read in Kavita doesn't reach the trackers.`,
          short: msg`Kavita is down`,
        },
}

/** The name of a button, or null for a call this page doesn't know: a newer server can have one. */
function actionLabel(entry: NeedsYouEntry, action: NeedsYouAction, words: Context): string | null {
  switch (action.code) {
    case 'open':
      return words.render(linkLabel(action.args.path))
    case 'queue.retry':
    case 'queue.retryFailed':
      return retryLabel(entry)
    case 'queue.removeFailed':
      return t`Remove from queue`
    case 'queue.reviewImport':
      return t`Look at the files`
    case 'queue.resume':
    case 'queue.resumeSeries':
      return t`Resume downloads`
    case 'dropFolder.run':
    case 'checks.refresh':
    case 'checks.refreshSource':
      return t`Check again`
    case 'checks.retryOperation':
      return t`Retry the repair`
    case 'catalogue.refresh':
      return t`Download it again`
    case 'sources.autoMatch':
      return t`Find sources`
    case 'tracker.connect':
      return t`Sign in again`
    case 'tracker.sync':
      return t`Sync again`
    default:
      return null
  }
}

/** The call can only be sent whole. One without its reason and source would take failures of another cause with it. */
const usable = (action: NeedsYouAction) =>
  action.code !== 'queue.removeFailed' || (Boolean(action.args.reason) && Boolean(action.args.source))

/** An entry in words: its icon, colour, sentence, reason and buttons. A kind this page doesn't know still reads. */
export function describeNeedsYou(entry: NeedsYouEntry, page: NeedsYouWords, now = Date.now()): NeedsYouText {
  const words: Context = { ...page, now }
  const known = Object.hasOwn(KINDS, entry.kind)
  const found: Words = known
    ? KINDS[entry.kind](entry, words)
    : { icon: IconAlertTriangle, title: t`Something needs a look`, reason: entry.detail ?? names(entry), short: msg`Needs a look` }

  const buttons = known
    ? entry.actions.filter(usable).flatMap((action, index): NeedsYouButton[] => {
        // Several gone entries are matched again one by one, each on its series.
        const first = entry.examples[0]?.seriesId
        if (entry.kind === 'tracker-entry-gone' && action.code === 'open' && action.args.path === '/scrobble' && first != null) {
          return [{ label: t`Open the first one`, action: { ...action, args: { path: `/series/${first}` } }, asks: false }]
        }
        // The main button's name belongs to the main action; for a caller without it the second stands alone.
        const leads = index === 0 && (action.code === 'open' || action.code === 'queue.reviewImport')
        const label = (leads ? mainLabel(entry, action, found) : null) ?? actionLabel(entry, action, words)
        return label === null ? [] : [{ label, action, asks: action.code === 'queue.removeFailed' }]
      })
    : []
  const path = areaPage(entry.area, page.admin)
  if (buttons.length === 0 && !entry.retryAt && path) {
    buttons.push({
      label: words.render(linkLabel(path)),
      action: { code: 'open', args: { path }, permission: entry.actions[0]?.permission ?? 'Admin' },
      asks: false,
    })
  }

  return {
    icon: found.icon,
    tone: entry.severity === 'blocked' ? 'danger' : entry.severity === 'waiting' ? 'neutral' : 'warn',
    title: found.title,
    reason: found.reason ?? null,
    short: words.render(found.short),
    covers: found.covers === true && entry.examples.length > 0,
    buttons,
  }
}

/** The kind's own name for its first button, unless what is left is another one: Show in queue, say. */
function mainLabel(entry: NeedsYouEntry, action: NeedsYouAction, found: Words): string | null {
  if (!found.main) return null
  if (entry.kind === 'download-failed') {
    return action.code === 'open' && action.args.path.includes('s=flaresolverr') ? found.main : null
  }
  return found.main
}
