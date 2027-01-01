import { ActionIcon, Button } from '@mantine/core'
import { plural, t } from '@lingui/core/macro'
import type { QueryClient } from '@tanstack/react-query'
import { useLayoutEffect, useRef, useState, useSyncExternalStore, type CSSProperties, type ReactNode } from 'react'
import { apiDelete, apiPost, apiPut } from '../../api/apiHelpers'
import { api, ApiError } from '../../api/client'
import { errorText } from '../../api/errorText'
import { deleteSeriesRequest, seriesRemoved, type SourceMatchState } from '../../api/hooks'
import type { InboxPush } from '../../api/inbox'
import { executeRestoreShortlistEntry } from '../../api/shortlist'
import { onHubEvent, onHubUp, quietInboxToast } from '../../api/signalr'
import type { ChapterDto, QueueHistoryDto, QueueItemDto, QueuePauseDto, SeriesDto } from '../../api/types'
import { chapterLabel } from '../../format'
import { announce } from '../../lib/announce'
import { listenForFollowedAdds, setFollowedMarks, shownPathname } from '../../lib/followedAdds'
import {
  FollowedAdds,
  followRow,
  isOnItsWay,
  isRunning,
  sourceCount,
  stepProgress,
  wayProgress,
  type FollowedAdd,
  type ReadyChapter,
} from '../../lib/followedAddsStore'
import { IconBook, IconX } from '../../lib/icons'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { appHistory } from '../../lib/pageTransition'
import { onTabStateCleared } from '../../lib/pageState'
import { actionTime, notifications, useHeldClock } from '../../lib/toast'
import { UndoClock } from '../../lib/undoClock'
import { namesOf } from '../../lib/undoGroup'
import { useKeptValue } from '../../lib/useKeptValue'
import { ProgressBar } from '../ui/ProgressBar'
import { Thumb } from '../ui/Thumb'

/** The series added during this visit. In memory only, so a reload forgets it. */
export const followedAdds = new FollowedAdds()

/** What the person who added may do, and with it which of the live events they get. */
export interface Follower {
  /** Queue events go to admins only. Anybody else goes from the match to what the mode says, then to ready. */
  hearsQueue: boolean
  mayRemove: boolean
  mayStopQueue: boolean
  mayChooseSource: boolean
}

let who: Follower = { hearsQueue: false, mayRemove: false, mayStopQueue: false, mayChooseSource: false }
let client: QueryClient | null = null
/** Goes up when somebody else signs in, so nothing begun before is finished in their name. */
let session = 0

/* --- What it is fed from -------------------------------------------------- */

/** How long nothing may move before the queue is asked what holds the series. */
const LOOK_AFTER_MS = 2500
const looks = new Map<number, ReturnType<typeof setTimeout>>()
let stop: (() => void) | null = null

const queueRows = async (seriesId: number) =>
  (await api<QueueHistoryDto>(`/queue?page=1&pageSize=200&seriesId=${seriesId}`)).items

/**
 * A chapter that is queued with its source known sends nothing until a worker takes it, so a paused or
 * busy queue is silent. One look when it goes quiet tells it apart from a series with nothing to download.
 */
function lookSoon(seriesId: number) {
  if (looks.has(seriesId)) return
  looks.set(
    seriesId,
    setTimeout(async () => {
      looks.delete(seriesId)
      if (!isQuiet(followedAdds.get(seriesId))) return
      const rows = who.hearsQueue ? await queueRows(seriesId).catch(() => null) : []
      if (rows && isQuiet(followedAdds.get(seriesId))) followedAdds.queue(seriesId, rows.map(followRow))
    }, LOOK_AFTER_MS),
  )
}

const isQuiet = (add: FollowedAdd | undefined) =>
  add !== undefined && add.found !== null && isOnItsWay(add) && ![...add.rows.values()].some(isRunning)

/** Finds out which chapter can be read, when the queue didn't say: for a member, or after a release or a lost connection. */
async function nameLanded(seriesId: number, chapterId: number) {
  const add = followedAdds.get(seriesId)
  if (add?.step === 'ready') return
  const row = add && [...add.rows.values()].find((one) => one.chapterId === chapterId)
  let chapter: ReadyChapter = { id: chapterId || null, number: row?.number ?? null, title: row?.title ?? null }
  if (add && !row) {
    const list = await api<ChapterDto[]>(`/chapter?seriesId=${seriesId}`).catch(() => [])
    const there = list.filter((one) => one.hasFile).sort((a, b) => (a.number ?? -1) - (b.number ?? -1))[0]
    if (there) {
      chapter = {
        id: there.id,
        number: there.number === null || there.isOneShot ? null : String(there.number),
        title: there.title,
      }
    }
  }
  followedAdds.landed(seriesId, chapter)
}

/** Events sent while the connection was down are gone, so each series is read once. */
async function catchUp({ seriesId, found }: FollowedAdd) {
  try {
    const series = await api<SeriesDto>(`/series/${seriesId}`)
    if (series.chapterFileCount > 0) return void (await nameLanded(seriesId, 0))
    if (series.sourceMatchPending) return
    if (found === null && who.mayChooseSource) {
      followedAdds.matchFinished(seriesId, (await api<unknown[]>(`/sourcemapping?seriesId=${seriesId}`)).length)
    }
    // What it remembers may be long over, so the queue is read even if a row seemed to run.
    if (who.hearsQueue) followedAdds.queue(seriesId, (await queueRows(seriesId)).map(followRow))
    else lookSoon(seriesId)
  } catch (error) {
    if (isGone(error)) followedAdds.forget(seriesId)
  }
}

/** Listens from the first add on, until somebody else signs in. */
function listen() {
  if (stop) return
  const off = [
    onHubEvent('sourceMatchProgress', (event: { seriesId: number; sourceName: string; state: SourceMatchState }) =>
      followedAdds.source(event.seriesId, event.sourceName, event.state),
    ),
    onHubEvent(
      'sourceMatchFinished',
      ({ seriesId, mappedCount, failedSources }: { seriesId: number; mappedCount: number; failedSources?: string[] }) => {
        followedAdds.matchFinished(seriesId, mappedCount, failedSources?.length)
        if (mappedCount > 0) lookSoon(seriesId)
      },
    ),
    onHubEvent('queueUpdated', (item: QueueItemDto) => {
      followedAdds.row(item.seriesId, followRow(item))
      if (isQuiet(followedAdds.get(item.seriesId))) lookSoon(item.seriesId)
    }),
    onHubEvent('chapterImported', ({ seriesId, chapterId }: { seriesId: number; chapterId: number }) => {
      void nameLanded(seriesId, chapterId)
    }),
    onHubUp(() => {
      for (const add of followedAdds.all()) if (add.step !== 'ready') void catchUp(add)
    }),
    followedAdds.subscribe(refresh),
    onTabStateCleared(() => {
      session++
      stop?.()
      followedAdds.clear()
      refresh()
    }),
  ]
  listenForFollowedAdds({
    removed: (seriesId) => followedAdds.forget(seriesId),
    path: (pathname) => {
      const reading = /^\/read\/(\d+)/.exec(pathname)
      if (reading) followedAdds.opened(Number(reading[1]))
      refresh()
    },
  })
  quietInboxToast(saysAgain)
  stop = () => {
    stop = null
    for (const one of off) one()
    for (const timer of looks.values()) clearTimeout(timer)
    looks.clear()
  }
}

/** What the toast of an add says itself. Once it is gone, the inbox has the word on how the match went. */
function saysAgain(item: InboxPush): boolean {
  const add = item.seriesId === null ? undefined : followedAdds.get(item.seriesId)
  if (!add) return false
  const inToast = followedAdds.shown().includes(add)
  switch (item.type) {
    case 'sourceMatchFinished':
      return inToast
    case 'smartDownloadQueued':
    case 'chapterDownloaded':
      return !add.over || inToast || (item.chapterId !== null && item.chapterId === add.chapter?.id)
    case 'downloadFailed':
      return inToast && add.step === 'failed'
    default:
      return false
  }
}

/* --- The add itself ------------------------------------------------------- */

/** From the press on Add. The ticket goes to `followAdd`, or back to `dropAdd` when nothing was added. */
export function beginAdd(providerId: string): object {
  listen()
  return followedAdds.begin(providerId)
}

export const dropAdd = (ticket: object) => followedAdds.drop(ticket)

/**
 * Says that a title is in the library now, and follows it until it can be read. A series is created even
 * when its folder could not be: that is a success with a warning, which stays until it is closed.
 * False when somebody else has signed in since the press, who must hear nothing of it.
 */
export function followAdd(
  ticket: object,
  series: SeriesDto,
  shown: { providerId: string; title: string; cover: string | null },
  by: Follower,
  queryClient: QueryClient,
): boolean {
  if (!followedAdds.expects(ticket)) return false
  who = by
  client = queryClient
  const warnings = series.warnings ?? []
  const { title } = shown
  if (warnings.length > 0) {
    notifications.show({ title: t`Added ${title}`, message: warnings.join(' '), color: 'var(--warn)', autoClose: false })
  }
  followedAdds.follow(ticket, { ...shown, seriesId: series.id, mode: series.monitorNewItems, shortlistEntry: series.shortlistEntry }, warnings.length > 0)
  // The match can be over before the answer is here, and nothing else would ask the queue then.
  if (isQuiet(followedAdds.get(series.id))) lookSoon(series.id)
  return true
}

const isGone = (error: unknown) => error instanceof ApiError && error.status === 404

/**
 * Takes the series out of the library again, and never a file. The server refuses while a worker holds one
 * of its downloads, so those are stopped first, with the rest of its queue held so that none takes their place.
 * A release can't be put back, so it goes last, when nothing else speaks against the Undo.
 */
async function undoAdd(seriesId: number): Promise<void> {
  const mine = session
  const mayGoOn = () => {
    if (session !== mine) throw new Error('Somebody else signed in')
  }
  const refuseFiles = async () => {
    const series = await api<SeriesDto>(`/series/${seriesId}`)
    if (series.chapterFileCount > 0) throw new Error(t`A chapter is already on disk.`)
    mayGoOn()
  }
  const shortlisted = followedAdds.get(seriesId)?.shortlistEntry
  followedAdds.undoing(seriesId)
  const cancelled: number[] = []
  let held = false
  try {
    await refuseFiles()
    if (who.mayStopQueue && (await queueRows(seriesId)).length > 0) {
      // A hold somebody set before stays theirs.
      const { series: paused } = await api<QueuePauseDto>('/queue/pause')
      mayGoOn()
      if (!paused?.some((one) => one.seriesId === seriesId)) {
        await apiPut('/queue/pause/series', { seriesId })
        held = true
      }
      const rows = (await queueRows(seriesId)).map(followRow)
      for (const row of rows.filter((one) => !one.release && isRunning(one))) {
        mayGoOn()
        if (await takeOffQueue(row.id)) cancelled.push(row.id)
      }
      // A torrent would go on in its client without its row.
      const releases = rows.filter((one) => one.release)
      if (releases.length > 0) await refuseFiles()
      for (const row of releases) {
        mayGoOn()
        await takeOffQueue(row.id)
      }
    }
    mayGoOn()
    // The server looks for a file once more, under its own lock.
    await deleteSeriesRequest(seriesId, false, false, true)
    if (client) {
      seriesRemoved(client, seriesId)
      if (shortlisted && session === mine) {
        // The series is gone either way, so this failing doesn't make it a failed Undo.
        await executeRestoreShortlistEntry(client, shortlisted).catch((error: unknown) =>
          notifications.show({
            title: t`Couldn't put ${shortlisted.title} back on your shortlist`,
            message: errorText(error),
            color: 'var(--danger)',
          }),
        )
      }
    }
  } catch (error) {
    if (isGone(error)) {
      followedAdds.forget(seriesId)
      return
    }
    await Promise.allSettled(cancelled.map((id) => apiPost(`/queue/${id}/restore`)))
    followedAdds.undoFailed(seriesId, errorText(error))
  } finally {
    // The hold is kept by id, so it goes with a removed series too.
    if (held) await apiDelete(`/queue/pause/series/${seriesId}`).catch(() => {})
  }
}

/** False when the row had left the queue by itself. */
async function takeOffQueue(rowId: number): Promise<boolean> {
  try {
    await apiDelete(`/queue/${rowId}?blockRelease=false`)
    return true
  } catch (error) {
    if (isGone(error)) return false
    throw error
  }
}

/** The chapter that became ready during this visit and wasn't opened since, for the series' own button. */
export function useReadyChapter(seriesId: number | null): ReadyChapter | null {
  return useSyncExternalStore(followedAdds.subscribe, () => {
    const add = seriesId === null ? undefined : followedAdds.get(seriesId)
    return add?.chapter?.id ? add.chapter : null
  })
}

/** Whether the series was taken out again since it was added. */
export function useAddUndone(seriesId: number | null | undefined): boolean {
  return useSyncExternalStore(followedAdds.subscribe, () => followedAdds.wasRemoved(seriesId))
}

/** "Read Ch. 1", or "Read" when the chapter has no number. */
export const readLabel = ({ number }: ReadyChapter) =>
  number === null ? t({ message: 'Read', context: 'open to read' }) : t`Read ${chapterLabel(number)}`

/* --- The toast ------------------------------------------------------------ */

type Action = 'undo' | 'series' | 'sources' | 'read' | 'library'

interface View {
  title: string
  line: string
  /** What the words are about. They fade over only when this changes, not with each source that answers. */
  topic: string
  tone: 'info' | 'ok' | 'warn' | 'danger' | null
  action: Action
  /** Which series the button is about. */
  about: FollowedAdd
  bar: { id: string; share: number } | null
}

const nameOf = ({ number, title }: { number: string | null; title: string | null }) =>
  number === null ? title : chapterLabel(number)

function viewOfOne(add: FollowedAdd): View {
  const { title, step, current, chapter } = add
  const undo: Action = who.mayRemove && add.landed.length === 0 ? 'undo' : 'series'
  const share = stepProgress(add)
  const view = { title, topic: step, about: add, tone: 'info' as View['tone'], bar: null as View['bar'] }
  if (add.undo && add.undo !== 'running') {
    const { reason } = add.undo
    return { ...view, topic: 'undo', line: t`Undo failed: ${reason}`, tone: 'danger', action: 'undo' }
  }
  switch (step) {
    case 'added':
      return { ...view, title: t`Added ${title}`, line: t`Looking for chapters`, tone: null, action: undo }
    case 'matching': {
      const { found, asked } = sourceCount(add)
      const bar = { id: step, share: share ?? 0 }
      // The words of the step before, until the first source has it.
      if (found === 0) return { ...view, title: t`Added ${title}`, topic: 'added', line: t`Looking for chapters`, tone: null, action: undo, bar }
      return {
        ...view,
        line: plural(asked, { one: `Found on ${found} of # source`, other: `Found on ${found} of # sources` }),
        action: undo,
        bar,
      }
    }
    case 'waiting':
      return { ...view, line: add.rows.size === 0 ? t`Waiting for Smart download` : t`Waiting in the queue`, action: undo }
    case 'downloading': {
      const name = current && nameOf(current)
      return {
        ...view,
        topic: `${step}:${name}`,
        line: name ? t`Downloading ${name}` : current?.release ? t`Downloading a volume` : t`Downloading`,
        action: undo,
        bar: { id: `row:${current?.id}`, share: share ?? 0 },
      }
    }
    case 'idle':
      return {
        ...view,
        title: t`Added ${title}`,
        line: add.mode === 'None' ? t`Nothing downloads by itself` : t`Only new chapters download`,
        tone: null,
        action: 'series',
      }
    case 'noSource':
      return { ...view, line: add.unsearched > 0 ? t`Some sources could not be searched` : t`No source has it yet`, tone: 'warn', action: who.mayChooseSource ? 'sources' : 'series' }
    case 'failed':
      return { ...view, line: t`The download failed`, tone: 'danger', action: 'series' }
    case 'ready': {
      const name = chapter && nameOf(chapter)
      return {
        ...view,
        line: name ? t`${name} is ready` : t`Ready to read`,
        tone: 'ok',
        action: chapter?.id ? 'read' : 'series',
        bar: { id: `row:${current?.id}`, share: 1 },
      }
    }
  }
}

/** Several adds in one toast: how many are where, and which one needs somebody. */
function viewOfMany(adds: readonly FollowedAdd[]): View {
  const under = adds.filter(isOnItsWay).length
  const ready = adds.filter((add) => add.step === 'ready')
  const lost = adds.filter((add) => add.step === 'noSource')
  const failed = adds.filter((add) => add.step === 'failed')
  const count = ready.length
  const title =
    under > 0
      ? count > 0
        ? plural(under, { one: `# on its way, ${count} ready`, other: `# on their way, ${count} ready` })
        : plural(under, { one: '# series on its way', other: '# series on their way' })
      : count > 0
        ? plural(count, { one: '# series is ready', other: '# series are ready' })
        : plural(adds.length, { one: '# series in your library', other: '# series in your library' })
  const { first, more } = namesOf(adds.map((add) => ({ name: add.title, covers: [], undo: () => {} })))
  const lostName = lost[0]?.title
  const failedName = failed[0]?.title
  const line =
    lost.length > 1
      ? plural(lost.length, { one: 'No source has # of them yet', other: 'No source has # of them yet' })
      : lostName
        ? t`No source has ${lostName} yet`
        : failed.length > 1
          ? plural(failed.length, { one: '# download failed', other: '# downloads failed' })
          : failedName
            ? t`The download of ${failedName} failed`
            : more > 0
              ? plural(more, { one: `${first} and # more`, other: `${first} and # more` })
              : first
  const only = ready.length === 1 && ready[0].chapter?.id ? ready[0] : null
  return {
    title,
    line,
    topic: `many:${title}:${line}`,
    tone: lost.length > 0 ? 'warn' : failed.length > 0 ? 'danger' : under > 0 ? 'info' : count > 0 ? 'ok' : null,
    action: only ? 'read' : 'library',
    about: only ?? adds[0],
    bar: { id: 'many', share: adds.reduce((sum, add) => sum + wayProgress(add), 0) / adds.length },
  }
}

const viewOf = (adds: readonly FollowedAdd[]) => (adds.length === 1 ? viewOfOne(adds[0]) : viewOfMany(adds))

interface Up {
  id: string | null
  clock: UndoClock
  /** What it was about when it was drawn last. */
  adds: readonly FollowedAdd[]
  topic: string
  /** The toast it stands in now. A copy in front takes over, and the old one going is no answer from anybody. */
  drawn: object
}

let up: Up | null = null

function takeDown() {
  const was = up
  up = null
  was?.clock.stop()
  if (was?.id) notifications.hide(was.id)
}

/** The toast went by itself or was closed, so its series left it. */
function gone(which: Up) {
  if (up !== which) return
  takeDown()
  followedAdds.leave()
}

let lastMarks = ''

/** Puts the marks and the toast in step with what is followed. */
function refresh() {
  const marks = followedAdds.marks()
  const written = JSON.stringify([...marks])
  if (written !== lastMarks) {
    lastMarks = written
    setFollowedMarks(marks)
  }

  const adds = followedAdds.shown()
  // The toasts lie over the reader's bar and tap zone. What happened meanwhile shows after it.
  if (adds.length === 0 || shownPathname().startsWith('/read/')) {
    if (up) takeDown()
    return
  }
  if (up?.adds === adds) return
  const { topic, title, line } = viewOf(adds)
  const joined = !up || adds.some((add) => !up?.adds.some((one) => one.seriesId === add.seriesId))
  const said = up?.topic
  if (!up) {
    const mine: Up = { id: null, adds, topic, drawn: {}, clock: new UndoClock(actionTime(), () => gone(mine)) }
    up = mine
  } else {
    up.adds = adds
    up.topic = topic
    up.clock.restart()
  }
  if (adds.some((add) => add.undo === 'running')) up.clock.hold('undo')
  else up.clock.release('undo')
  if (said !== topic) {
    const mine = up
    const drawn = (mine.drawn = {})
    mine.id = notifications.own(mine.id, <FollowToast clock={mine.clock} onClose={() => gone(mine)} />, {
      front: joined,
      onDismiss: () => {
        if (mine.drawn === drawn) gone(mine)
      },
    })
    announce(`${title}. ${line}`)
  }
}

function press(action: Action, add: FollowedAdd) {
  if (action === 'undo') return void undoAdd(add.seriesId)
  if (up) gone(up)
  switch (action) {
    case 'read':
      return appHistory.push(`/read/${add.chapter?.id}`)
    case 'sources':
      return appHistory.push(`/series/${add.seriesId}#sources`)
    case 'series':
      return appHistory.push(`/series/${add.seriesId}`)
    case 'library':
      return appHistory.push('/library')
  }
}

/** What a button of the toast says. A function, so the language is the one on screen. */
function actionLabel(action: Action, add: FollowedAdd): string {
  switch (action) {
    case 'undo':
      return add.undo && add.undo !== 'running' ? t`Try again` : t`Undo`
    case 'read':
      return t({ message: 'Read', context: 'open to read' })
    case 'sources':
      return t`Choose a source`
    case 'series':
      return t`Go to series`
    case 'library':
      return t`Go to Library`
  }
}

/**
 * Fade: what was there goes in place while its follower comes. The element stays, and with it the focus;
 * `fresh` starts a new one, for a bar that must not run from the old length to the new.
 */
function Swap({ topic, className, fresh, children }: { topic: string; className: string; fresh?: boolean; children: ReactNode }) {
  const [now, setNow] = useState<{ topic: string; children: ReactNode; old: ReactNode }>({ topic, children, old: null })
  if (now.topic !== topic) setNow({ topic, children, old: now.children })
  else if (now.children !== children) setNow({ ...now, children })
  const here = useRef<HTMLSpanElement>(null)
  const seen = useRef(topic)
  useLayoutEffect(() => {
    if (seen.current === topic) return
    seen.current = topic
    here.current?.animate?.([{ opacity: 0 }, { opacity: 1 }], { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS })
  }, [topic])
  return (
    <span className={`maki-follow-swap ${className}`}>
      <span key={fresh ? topic : undefined} ref={here}>
        {now.children}
      </span>
      {now.old && (
        <span
          key={`${topic} old`}
          className="mv-fade-out"
          aria-hidden
          inert
          onAnimationEnd={() => setNow((one) => ({ ...one, old: null }))}
        >
          {now.old}
        </span>
      )}
    </span>
  )
}

export function FollowToast({ clock, onClose }: { clock: UndoClock; onClose: () => void }) {
  const adds = useSyncExternalStore(followedAdds.subscribe, followedAdds.shown)
  const held = useHeldClock(clock)
  // Its last words, while it goes.
  const shown = useKeptValue(adds.length > 0 ? adds : null)
  const undoing = shown !== null && viewOf(shown).about.undo === 'running'
  const toast = useRef<HTMLDivElement>(null)
  const pressed = useRef(false)
  // A busy button is disabled, which takes the focus from it. It gets it back when Undo failed.
  useLayoutEffect(() => {
    if (undoing || !pressed.current) return
    pressed.current = false
    // By its place: the copy that fades out is a button too.
    if (document.activeElement === document.body) toast.current?.querySelector<HTMLElement>('.maki-follow-button > :not([inert]) button')?.focus()
  }, [undoing])
  if (!shown) return null
  const { title, line, topic, tone, action, about, bar } = viewOf(shown)
  const label = actionLabel(action, about)
  return (
    // Not read out from Sonner's live region, where every page would be: `announce` says each step once.
    <div
      ref={toast}
      className="maki-toast maki-undo maki-follow"
      role="group"
      aria-label={title}
      aria-live="off"
      data-many={shown.length > 1 || undefined}
      style={tone ? ({ '--undo-tone': `var(--${tone})` } as CSSProperties) : undefined}
      {...held}
    >
      <span className="maki-undo-covers">
        {shown.slice(-3).map((add) => (
          <Thumb key={add.seriesId} className="mv-fade" src={add.cover} width={40} />
        ))}
      </span>
      <Swap topic={topic} className="maki-follow-text">
        <span className="maki-undo-text">
          <span className="maki-undo-title">{title}</span>
          <span className="maki-undo-line" data-tone={tone ?? undefined}>
            {line}
          </span>
        </span>
      </Swap>
      <Swap topic={label} className="maki-follow-button">
        <Button
          size="xs"
          variant={action === 'read' ? 'filled' : 'default'}
          leftSection={action === 'read' ? <IconBook size={16} /> : undefined}
          data-read={action === 'read' ? (about.chapter?.id ?? undefined) : undefined}
          aria-label={action === 'read' ? t`Read ${about.title}` : undefined}
          loading={undoing}
          onClick={() => {
            pressed.current = action === 'undo'
            press(action, about)
          }}
        >
          {label}
        </Button>
      </Swap>
      <ActionIcon className="maki-undo-close" variant="subtle" color="var(--neutral)" size="md" aria-label={t`Close`} onClick={onClose}>
        <IconX size={16} />
      </ActionIcon>
      <Swap topic={bar?.id ?? 'none'} className="maki-follow-bar" fresh>
        {bar && <ProgressBar kind={tone === 'ok' ? 'disk' : 'working'} moving={false} value={bar.share * 100} size={3} />}
      </Swap>
    </div>
  )
}
