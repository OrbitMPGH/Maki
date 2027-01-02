import '../../styles/reader'
import {
  memo,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type CSSProperties,
  type KeyboardEvent as ReactKeyboardEvent,
  type ReactNode,
} from 'react'
import { VisuallyHidden } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { Trans, useLingui } from '@lingui/react/macro'
import { useChapters, useDownloadChapters, useSeriesQueueChapters } from '../../api/hooks'
import { useSeriesReadProgress } from '../../api/reader'
import { useAuth } from '../../auth/AuthProvider'
import {
  CHAPTER_GROUPING_STORAGE_KEY,
  CHAPTER_GROUPINGS,
  CHAPTER_SORT_STORAGE_KEY,
  CHAPTER_SORTS,
  isDescendingSort,
  mostHaveVolumes,
  volumeQueueState,
  type VolumeQueueState,
} from '../../components/series/chapterTable'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListState, SkeletonRows } from '../../components/ui/ListState'
import { SearchInput } from '../../components/ui/SearchInput'
import { readStored } from '../../components/ui/viewPrefs'
import { useConnectivity } from '../../lib/connectivity'
import { IconCheck, IconDownload } from '../../lib/icons'
import { comboFromEvent, useShortcutBindings } from '../../lib/shortcuts'
import { notifications } from '../../lib/toast'
import { useOfflineChapters } from '../../pwa/offlineChapters'
import { canOpen, chapterListItems, searchRows, type ChapterRow, type ListItem } from './chapterListRows'

/** Rows drawn past each edge of the list. */
const OVERSCAN = 8
const NO_IDS: ReadonlySet<number> = new Set()

/** In rem, so the rows grow with the text. */
const HEIGHTS = { desk: { chapter: 2.5, volume: 2 }, phone: { chapter: 3, volume: 2.25 } }

export interface ChapterListProps {
  seriesId: number
  /** The chapter on screen. */
  chapterId: number
  /** Where the reader is in it, counted from 1. Null while nothing is recorded. */
  here: { page: number; pageCount: number } | null
  phone: boolean
  /** `back` for a chapter before the one on screen. */
  onChoose: (chapterId: number, label: string, back: boolean) => void
  onClose: () => void
}

/** The first and last item on screen, by where each one starts. */
function shownRange(tops: readonly number[], from: number, to: number): [number, number] {
  const at = (y: number) => {
    let low = 0
    let high = tops.length - 1
    while (low < high) {
      const middle = (low + high + 1) >> 1
      if (tops[middle] <= y) low = middle
      else high = middle - 1
    }
    return low
  }
  return [at(from), at(to)]
}

function RowState({ row, here, offline }: { row: ChapterRow; here: ChapterListProps['here']; offline: boolean }) {
  if (offline) return <Trans>Not available offline</Trans>
  if (row.state === 'coming')
    return (
      <span className="reader-chapter-coming">
        <Trans>On its way</Trans>
      </span>
    )
  if (row.state === 'lost') return <Trans>File missing</Trans>
  const done = (
    <span className="reader-chapter-done">
      <IconCheck size={16} aria-hidden />
      <VisuallyHidden>
        <Trans>Read</Trans>
      </VisuallyHidden>
    </span>
  )
  if (row.state === 'missing' || row.state === 'unwanted')
    return (
      <>
        {row.read && done}
        {row.state === 'unwanted' ? <Trans>Not wanted</Trans> : <Trans>Not downloaded</Trans>}
      </>
    )
  if (row.state === 'read') return done
  const page = here ?? (row.state === 'reading' ? row : null)
  if (page === null)
    return (
      <VisuallyHidden>
        <Trans>Unread</Trans>
      </VisuallyHidden>
    )
  const pageIndex = page.page
  const { pageCount } = page
  // A read brought in from another server has no page count until the reader opens it.
  return pageCount > 0 ? (
    <Trans>
      Page {pageIndex}/{pageCount}
    </Trans>
  ) : (
    <Trans>Reading</Trans>
  )
}

/** One chapter. */
const Row = memo(function Row({
  row,
  here,
  present,
  offline,
  mayAsk,
  tabStop,
  onChoose,
  onAsk,
}: {
  row: ChapterRow
  here: ChapterListProps['here']
  present: boolean
  /** The device has no connection and has not saved this chapter. */
  offline: boolean
  mayAsk: boolean
  tabStop: boolean
  onChoose: (row: ChapterRow) => void
  onAsk: (row: ChapterRow) => void
}) {
  const { t } = useLingui()
  const readable = canOpen(row) && !offline
  const asks = !offline && isAskable(row, mayAsk)
  const chapterLbl = row.label
  const inside = (
    <>
      <span className="reader-chapter-number">{row.label}</span>
      <span className="reader-chapter-title">{row.title}</span>
      <span className="reader-chapter-state">
        {/* The button says what is wrong by being there, so only a chapter switched off needs the words. */}
        {asks && row.state === 'missing' && !row.read ? null : <RowState row={row} here={present ? here : null} offline={offline} />}
        {asks && <IconDownload size={16} aria-hidden />}
      </span>
    </>
  )
  const shared = {
    className: 'reader-chapter',
    'data-row': row.id,
    'data-state': readable ? row.state : 'away',
    'data-present': present || undefined,
  }
  if (!readable && !asks) return <div {...shared}>{inside}</div>
  return (
    <button
      type="button"
      {...shared}
      tabIndex={tabStop ? 0 : -1}
      aria-current={present || undefined}
      aria-label={asks ? t`Download ${chapterLbl}` : undefined}
      data-read={readable && !present ? row.id : undefined}
      onClick={() => (asks ? onAsk(row) : onChoose(row))}
    >
      {inside}
    </button>
  )
})

const isAskable = (row: ChapterRow, mayAsk: boolean) => mayAsk && (row.state === 'missing' || row.state === 'unwanted')

/** Every chapter of the series, with the one on screen in the middle. Only the rows in view are in the page. */
export default function ChapterList({ seriesId, chapterId, here, phone, onChoose, onClose }: ChapterListProps) {
  const { t, i18n } = useLingui()
  const queryClient = useQueryClient()
  const { can } = useAuth()
  const mayAsk = can('DownloadChapters')
  const offline = useConnectivity() === 'offline'
  const { records } = useOfflineChapters()
  const bindings = useShortcutBindings()
  const chapters = useChapters(seriesId)
  const progress = useSeriesReadProgress(seriesId)
  const queued = useSeriesQueueChapters(seriesId, !offline)
  const download = useDownloadChapters()

  const [search, setSearch] = useState('')
  const [asked, setAsked] = useState<ReadonlySet<number>>(NO_IDS)
  const [active, setActive] = useState<number | null>(null)

  const queue = useMemo(() => {
    const states = new Map<number, VolumeQueueState>()
    for (const item of queued.data ?? []) {
      const state = volumeQueueState(item.status)
      if (state !== null) states.set(item.chapterId, state)
    }
    return states
  }, [queued.data])
  // A chapter that leaves the queue has landed or was dropped. Not everyone gets that pushed.
  const inQueue = useRef(queue)
  useEffect(() => {
    const before = inQueue.current
    inQueue.current = queue
    if ([...before.keys()].some((id) => !queue.has(id))) {
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId], exact: true })
    }
    setAsked((current) => ([...current].some((id) => queue.has(id)) ? new Set([...current].filter((id) => !queue.has(id))) : current))
  }, [queue, queryClient, seriesId])

  const [sort] = useState(() => readStored(CHAPTER_SORT_STORAGE_KEY, CHAPTER_SORTS, 'asc'))
  const [grouping] = useState(() => readStored(CHAPTER_GROUPING_STORAGE_KEY, CHAPTER_GROUPINGS, 'auto'))
  const all = useMemo(() => {
    if (!chapters.data || !progress.data) return undefined
    return chapterListItems(chapters.data, {
      progress: new Map(progress.data.map((saved) => [saved.chapterId, saved])),
      queue,
      asked,
      sort,
      grouped: grouping === 'on' || (grouping === 'auto' && mostHaveVolumes(chapters.data)),
    })
    // The labels are translated as the rows are made.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [chapters.data, progress.data, queue, asked, sort, grouping, i18n.locale])
  const items = useMemo(() => (all ? searchRows(all, search) : []), [all, search])
  // One column for the numbers, as wide as the longest: a volume stands in only some of them.
  const longest = useMemo(() => Math.max(0, ...(all ?? []).map((item) => (item.kind === 'chapter' ? item.label.length : 0))), [all])

  const savedHere = (id: number) => {
    const state = records.get(id)?.state
    return state === 'saved' || state === 'stale'
  }
  const away = (row: ChapterRow) => offline && row.id !== chapterId && !savedHere(row.id)
  const opens = (item: ListItem): item is ChapterRow => item.kind === 'chapter' && canOpen(item) && !away(item)
  const acts = (item: ListItem) => item.kind === 'chapter' && !away(item) && (canOpen(item) || isAskable(item, mayAsk))

  const heights = useMemo(() => {
    const rem = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16
    const { chapter, volume } = HEIGHTS[phone ? 'phone' : 'desk']
    return { chapter: Math.round(chapter * rem), volume: Math.round(volume * rem) }
  }, [phone])
  const { tops, total } = useMemo(() => {
    let at = 0
    const starts = items.map((item) => {
      const top = at
      at += heights[item.kind]
      return top
    })
    return { tops: starts, total: at }
  }, [items, heights])

  const scroller = useRef<HTMLDivElement>(null)
  const field = useRef<HTMLInputElement>(null)
  const [range, setRange] = useState<[number, number]>([0, 0])
  const measure = useCallback(() => {
    const el = scroller.current
    if (!el || tops.length === 0) return
    const [from, to] = shownRange(tops, el.scrollTop, el.scrollTop + el.clientHeight)
    setRange((current) => (current[0] === from && current[1] === to ? current : [from, to]))
  }, [tops])

  const ready = all !== undefined
  // Only what takes a skeleton's place fades in.
  const [waited] = useState(!ready)
  const place = useRef({ items, tops })
  place.current = { items, tops }
  // The chapter on screen in the middle, and a search's best answer at the top.
  useLayoutEffect(() => {
    const el = scroller.current
    if (!el || !ready) return
    const now = place.current
    const at = search.trim() === '' ? now.items.findIndex((item) => item.kind === 'chapter' && item.id === chapterId) : -1
    el.scrollTop = at < 0 ? 0 : now.tops[at] - (el.clientHeight - heights.chapter) / 2
  }, [ready, search, chapterId, heights])
  useLayoutEffect(measure, [measure])
  useEffect(() => {
    const el = scroller.current
    if (!el || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(measure)
    observer.observe(el)
    return () => observer.disconnect()
  }, [measure])

  // Keys work at once, and the search field stays shut on a phone, where it would bring the keyboard up.
  useEffect(() => {
    scroller.current?.focus({ preventScroll: true })
  }, [])

  const find = (id: number | null) => items.findIndex((item) => item.kind === 'chapter' && item.id === id)
  const activeAt = find(active)
  const presentAt = find(chapterId)
  const stopAt =
    activeAt >= 0 && acts(items[activeAt]) ? activeAt : presentAt >= 0 && acts(items[presentAt]) ? presentAt : items.findIndex(acts)

  const wantsFocus = useRef<number | null>(null)
  useLayoutEffect(() => {
    if (wantsFocus.current === null) return
    scroller.current?.querySelector<HTMLElement>(`[data-row="${wantsFocus.current}"]`)?.focus({ preventScroll: true })
    wantsFocus.current = null
  })
  const goToRow = (at: number) => {
    const item = items[at]
    const el = scroller.current
    if (item?.kind !== 'chapter' || !el) return
    const top = tops[at]
    const bottom = top + heights.chapter
    if (top < el.scrollTop) el.scrollTop = top
    else if (bottom > el.scrollTop + el.clientHeight) el.scrollTop = bottom - el.clientHeight
    wantsFocus.current = item.id
    setActive(item.id)
    measure()
  }

  const latest = useRef<(row: ChapterRow) => void>(() => {})
  latest.current = (row) => {
    const place = (id: number) => (all ?? []).findIndex((item) => item.kind === 'chapter' && item.id === id)
    onChoose(row.id, row.label, place(row.id) < place(chapterId) !== isDescendingSort(sort))
  }
  const choose = useCallback((row: ChapterRow) => latest.current(row), [])
  const { mutateAsync: queueChapters } = download
  const ask = useCallback(
    (row: ChapterRow) => {
      const take = () => setAsked((current) => new Set([...current].filter((id) => id !== row.id)))
      setAsked((current) => new Set(current).add(row.id))
      setActive(row.id)
      // The button goes with the press; the keys stay with the list.
      scroller.current?.focus({ preventScroll: true })
      queueChapters([row.id]).then(
        (answer) => {
          if (answer.queued > 0) return
          take()
          notifications.show({ message: answer.error ?? t`Nothing to queue, those chapters are already on disk` })
        },
        take, // the global handler has said why
      )
    },
    [queueChapters, t],
  )

  const onKeyDown = (event: ReactKeyboardEvent) => {
    if (event.nativeEvent.isComposing) return
    const typing = event.target === field.current
    const step = event.key === 'ArrowDown' ? 1 : event.key === 'ArrowUp' ? -1 : 0
    if (step !== 0) {
      event.preventDefault()
      if (typing) {
        if (step > 0) goToRow(search.trim() === '' ? stopAt : items.findIndex(acts))
        return
      }
      // The first press leaves the chapter on screen, which already stands out.
      let at = activeAt >= 0 ? activeAt + step : stopAt === presentAt ? stopAt + step : stopAt
      while (at >= 0 && at < items.length && !acts(items[at])) at += step
      if (at >= 0 && at < items.length) goToRow(at)
      else if (step < 0) field.current?.focus()
      return
    }
    if (typing) {
      if (event.key !== 'Enter') return
      event.preventDefault()
      const first = search.trim() === '' ? undefined : items.find(opens)
      if (first) choose(first)
      return
    }
    if (event.key === 'Home' || event.key === 'End') {
      event.preventDefault()
      goToRow(event.key === 'Home' ? items.findIndex(acts) : items.findLastIndex(acts))
      return
    }
    // Any other character starts a search. The one that closes the list is the reader's to answer.
    if (event.key.length !== 1 || event.key === ' ' || event.ctrlKey || event.metaKey || event.altKey) return
    const combo = comboFromEvent(event.nativeEvent)
    if (combo === null || !bindings['reader.chapters'].includes(combo)) field.current?.focus()
  }

  const failed = chapters.isError ? chapters : progress
  const query = {
    data: all,
    isError: chapters.isError || progress.isError,
    error: failed.error,
    isFetching: chapters.isFetching || progress.isFetching,
    refetch: () => Promise.all([chapters.refetch(), progress.refetch()]),
  }

  const from = Math.max(0, range[0] - OVERSCAN)
  const to = Math.min(items.length - 1, range[1] + OVERSCAN)
  const drawn: number[] = []
  for (let at = from; at <= to; at++) drawn.push(at)
  // The row the Tab key stops at stays in the page however far the list has scrolled.
  if (stopAt >= 0 && stopAt < from) drawn.unshift(stopAt)
  else if (stopAt > to) drawn.push(stopAt)

  const drawRow = (at: number): ReactNode => {
    const item = items[at]
    if (item.kind === 'volume') {
      const { volume } = item
      return volume === null ? <Trans>No volume</Trans> : <Trans>Volume {volume}</Trans>
    }
    const present = item.id === chapterId
    return (
      <Row
        row={item}
        here={present ? here : null}
        present={present}
        offline={away(item)}
        mayAsk={mayAsk}
        tabStop={at === stopAt}
        onChoose={present ? onClose : choose}
        onAsk={ask}
      />
    )
  }

  return (
    <div className="reader-chapters-body" onKeyDown={onKeyDown}>
      <SearchInput
        ref={field}
        className="reader-chapters-search"
        placeholder={t`Number or title`}
        aria-label={t`Number or title`}
        value={search}
        onChange={(event) => setSearch(event.currentTarget.value)}
        onClear={() => {
          setSearch('')
          field.current?.focus()
        }}
      />
      <div ref={scroller} className="reader-chapters-scroll" tabIndex={-1} data-autofocus onScroll={measure}>
        <ListState
          query={query}
          count={items.length}
          skeleton={<SkeletonRows rows={12} height={32} gap={8} />}
          errorTitle={t`Couldn't load the chapters`}
          empty={<EmptyState compact title={search.trim() === '' ? t`No chapters listed` : t`Nothing matches`} />}
        >
          <div className={waited ? 'reader-chapters-rows mv-fade' : 'reader-chapters-rows'} role="list" aria-label={t`Chapters`} style={{ height: total, '--longest-number': longest } as CSSProperties}>
            {drawn.map((at) => {
              const item = items[at]
              return (
                <div
                  key={item.kind === 'volume' ? item.key : item.id}
                  role="listitem"
                  aria-setsize={items.length}
                  aria-posinset={at + 1}
                  className={item.kind === 'volume' ? 'reader-chapters-volume' : undefined}
                  style={{ top: tops[at], height: heights[item.kind] }}
                >
                  {drawRow(at)}
                </div>
              )
            })}
          </div>
        </ListState>
      </div>
    </div>
  )
}
