import { type ReactNode, useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { VisuallyHidden } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { IconChevronLeft, IconChevronRight, IconCircleCheck } from '../../lib/icons'
import { useChapters } from '../../api/hooks'
import { useSeriesReadProgress } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import { chapterLabel as houseChapterLabel } from '../../format'
import { reduceMotion } from '../../lib/a11yPrefs'
import { ListError, listState } from '../ui/ListState'
import { chapterLabel, readStateOf } from './chapterTable'
import {
  CellActionLabel,
  CellPopover,
  ChapterMapGrid,
  type CellKind,
  type MapCell,
  CellSwatch,
  mapGeometry,
  useBoxWidth,
} from './ChapterMap'

/** A cell's state in words, mid-sentence: its tooltip and its spoken label. */
export const CELL_WORDS: Record<CellKind, MessageDescriptor> = {
  read: msg`read`,
  current: msg`current`,
  next: msg`up next`,
  disk: msg`on disk`,
  unread: msg`unread`,
  wanted: msg`wanted`,
  skipped: msg`not wanted`,
  gap: msg`not at any source`,
}

/** The same states as a line of their own, for the popover. */
export const CELL_STATES: Record<CellKind, MessageDescriptor> = {
  read: msg`Read`,
  current: msg`In progress`,
  next: msg`Up next`,
  disk: msg`On disk`,
  unread: msg`Unread`,
  wanted: msg`Wanted`,
  skipped: msg`Not wanted`,
  gap: msg`Not at any source`,
}

const RANGE = 100
/** Above this many cells "All" goes, so a huge reported total never mounts a button per chapter. */
const ALL_LIMIT = 1000

/** The Progress card's figures, so the legend reads the same numbers as the bars it replaces. */
export interface MapFigures {
  readCount: number | null
  /** The downloaded chapters Read counts out of. */
  readTotal: number
  diskHave: number
  diskTotal: number
  diskComplete: boolean
  /** Every chapter in the On disk total has Wanted on, so it may be called wanted. */
  diskWanted: boolean
  missingWanted: number
  notWanted: number
}

function shortNumber(c: ChapterDto): string {
  if (c.number !== null) return String(c.number)
  if (c.volume !== null) return `V${c.volume}`
  return '·'
}

/** Language copies of one chapter share this; null for a chapter that has no number to share. */
function slotOf(c: ChapterDto): string | null {
  if (c.number === null) return null
  return c.number > 0 ? `${c.number}` : `${c.number}/${c.volume ?? ''}`
}

const isOnDisk = (c: ChapterDto) => c.hasFile && !c.fileMissing

/**
 * The Progress card's chapter map: one cell per chapter in the Chapters tab's order (other
 * languages' copies of a chapter share its cell), plus one per chapter MangaBaka lists past the
 * sources' last. It loads the same chapter list and read state the Chapters tab does, only once it
 * is open.
 */
export function SeriesChapterMap({
  seriesId,
  open,
  continueAt,
  sourceGap,
  figures,
  pulseKey,
  onShowChapter,
}: {
  seriesId: number
  open: boolean
  continueAt: { chapterId: number; page: number } | null
  sourceGap: { highest: number; missing: number } | null
  figures: MapFigures
  pulseKey: number
  onShowChapter: (chapterId: number | null) => void
}) {
  const { t, i18n } = useLingui()
  const navigate = useNavigate()
  const phone = useMediaQuery('(max-width: 40em)') ?? false
  const chaptersQuery = useChapters(seriesId, open)
  const progressQuery = useSeriesReadProgress(seriesId, open)
  const { data: progressRows } = progressQuery
  // Cells are coloured by read state, so the map waits for it rather than painting every chapter
  // unread first and the Read figure as 0.
  const progressPending = listState(progressQuery) === 'pending'
  const chapters = progressPending ? undefined : chaptersQuery.data

  const chapterCells = useMemo<MapCell[]>(() => {
    if (!chapters) return []
    const progress = new Map((progressRows ?? []).map((p) => [p.chapterId, p]))
    const word = (kind: CellKind) => i18n._(CELL_WORDS[kind])
    const isRead = (c: ChapterDto) => readStateOf(progress.get(c.id)).read
    const groups: ChapterDto[][] = []
    const bySlot = new Map<string, ChapterDto[]>()
    for (const c of chapters) {
      const slot = slotOf(c)
      const group = slot !== null ? bySlot.get(slot) : undefined
      if (group) {
        group.push(c)
        continue
      }
      const fresh = [c]
      groups.push(fresh)
      if (slot !== null) bySlot.set(slot, fresh)
    }
    return groups.map((copies) => {
      const read = copies.some(isRead)
      const onDisk = copies.some(isOnDisk)
      const here = continueAt ? copies.find((c) => c.id === continueAt.chapterId) : undefined
      // The copy the reader opens: the chapter Read resumes, else one on disk, a read one first.
      const openable = copies.filter(isOnDisk).sort((a, b) => Number(isRead(b)) - Number(isRead(a)))
      const opener = here && isOnDisk(here) ? here : openable[0]
      const c = here ?? opener ?? copies[0]
      let kind: CellKind
      if (here && continueAt) kind = continueAt.page > 0 ? 'current' : 'next'
      else if (read) kind = 'read'
      else if (onDisk) kind = 'disk'
      else if (copies.every((x) => x.delistedAt)) kind = 'gap'
      else if (copies.some((x) => x.wanted)) kind = 'wanted'
      else kind = 'skipped'
      const number = c.number
      // Without the volume, as Home's map and the Read button name a chapter.
      const title = number !== null && !c.isOneShot ? houseChapterLabel(number) : chapterLabel(c)
      const page = here && continueAt && continueAt.page > 0 ? continueAt.page + 1 : null
      const pages = progress.get(c.id)?.pageCount ?? 0
      const gone = kind === 'read' && !onDisk
      const where = kind === 'current' || kind === 'next' ? (onDisk ? word('disk') : null) : word(kind)
      const missing = t`not on disk`
      const parts = [title, where, gone ? missing : null, kind === 'next' ? word('next') : null].filter(Boolean)
      let tip = parts.join(' · ')
      if (page !== null) tip = pages > 0 ? t`${tip} · page ${page} of ${pages}` : t`${tip} · page ${page}`
      let state = gone ? t`Read, not on disk` : i18n._(CELL_STATES[kind])
      if (page !== null) state = pages > 0 ? t`In progress, page ${page} of ${pages}` : t`In progress, page ${page}`
      const spoken = number !== null ? t`Chapter ${number}` : title
      const spokenState = word(kind)
      let label = t`${spoken}, ${spokenState}`
      if (gone) label = t`${label}, not on disk`
      if (page !== null) label = pages > 0 ? t`${label}, page ${page} of ${pages}` : t`${label}, page ${page}`
      return {
        key: String(c.id),
        chapterId: c.id,
        opens: opener?.id ?? null,
        number: shortNumber(c),
        kind,
        title,
        state,
        tip,
        label,
      }
    })
    // `i18n.locale` re-renders the words when the language changes.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [chapters, progressRows, continueAt, i18n.locale, t])

  // Chapters no source has are drawn only for the range on screen: a reported total can be huge.
  const gapMissing = sourceGap?.missing ?? 0
  const gapBase = sourceGap ? Math.floor(sourceGap.highest) : 0
  const count = chapterCells.length + gapMissing
  const cellAt = useCallback(
    (i: number): MapCell => {
      if (i < chapterCells.length) return chapterCells[i]
      const number = gapBase + i - chapterCells.length + 1
      const title = houseChapterLabel(number)
      const state = i18n._(CELL_WORDS.gap)
      return {
        key: `gap-${number}`,
        chapterId: null,
        opens: null,
        number: String(number),
        kind: 'gap',
        title,
        state: i18n._(CELL_STATES.gap),
        tip: `${title} · ${state}`,
        label: t`Chapter ${number}, ${state}`,
      }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [chapterCells, gapBase, i18n.locale, t],
  )

  const hereIndex = chapterCells.findIndex((c) => c.kind === 'current' || c.kind === 'next')
  const rangeCount = count > RANGE ? Math.ceil(count / RANGE) : 0
  const yourRange = hereIndex >= 0 ? Math.floor(hereIndex / RANGE) : 0
  const allowAll = count <= ALL_LIMIT
  // Above 300 chapters the map opens on the range you are in; "All" stays one pill away up to ALL_LIMIT.
  const [range, setRange] = useState<{ seriesId: number; value: number | null; step: number } | null>(null)
  const chosen = range?.seriesId === seriesId ? range.value : rangeCount > 0 && count > 300 ? yourRange : null
  const picked = chosen === null && !allowAll ? yourRange : chosen
  const stepAt = range?.seriesId === seriesId ? range.step : picked ?? yourRange
  const choose = (value: number | null) =>
    setRange({ seriesId, value, step: value ?? stepAt })

  const shown = useMemo(() => {
    const from = picked === null ? 0 : picked * RANGE
    const to = picked === null ? count : Math.min(count, from + RANGE)
    const out: MapCell[] = []
    for (let i = from; i < to; i++) out.push(cellAt(i))
    return out
  }, [picked, count, cellAt])
  const [boxRef, width] = useBoxWidth<HTMLDivElement>()
  const geometry = mapGeometry(width || 320, shown.length, 'series', picked !== null, phone)
  const scrolls = picked === null && count > 300 && !phone

  // The box's height animates when the range changes. `natural` is its height after the last
  // render, read before this one's layout replaces it.
  const box = useRef<HTMLDivElement | null>(null)
  const natural = useRef(0)
  // Stable: a new function each render would detach and attach the box, and render the map again.
  const setBox = useCallback(
    (el: HTMLDivElement | null) => {
      box.current = el
      boxRef(el)
    },
    [boxRef],
  )
  const clampHeight = (h: number) => (scrolls ? Math.min(h, 352) : h)
  useLayoutEffect(() => {
    const el = box.current
    if (!el) return
    const from = natural.current
    const to = clampHeight(el.scrollHeight)
    if (!from || from === to || reduceMotion() || !open) return
    el.style.height = `${from}px`
    el.dataset.anim = ''
    void el.offsetHeight
    el.style.height = `${to}px`
    const done = () => {
      el.style.height = ''
      delete el.dataset.anim
    }
    const timer = window.setTimeout(done, 320)
    return () => {
      window.clearTimeout(timer)
      done()
    }
    // Only a range change animates; every other change lands at once.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [picked])
  useLayoutEffect(() => {
    if (box.current) natural.current = clampHeight(box.current.scrollHeight)
  })

  const [focusKey, setFocusKey] = useState(0)
  const [jumpPulse, setJumpPulse] = useState(0)
  const [popover, setPopover] = useState<{ cell: MapCell; el: HTMLButtonElement } | null>(null)

  const act = useCallback(
    (cell: MapCell) => {
      if (cell.opens !== null) navigate(`/read/${cell.opens}`)
      else onShowChapter(cell.chapterId)
    },
    [navigate, onShowChapter],
  )
  const onActivate = (cell: MapCell, el: HTMLButtonElement) => {
    if (geometry.mode === 'big') act(cell)
    else setPopover({ cell, el })
  }
  const closePopover = useCallback((refocus: boolean) => {
    setPopover((current) => {
      if (refocus) current?.el.focus({ preventScroll: true })
      return null
    })
  }, [])

  const here = hereIndex >= 0 ? chapterCells[hereIndex] : null
  const allRead = count > 0 && gapMissing === 0 && chapterCells.every((c) => c.kind === 'read')
  const hereTitle = here?.title ?? ''
  const herePage = continueAt && continueAt.page > 0 ? continueAt.page + 1 : null

  const rangeLabel = (i: number) => {
    const first = i * RANGE < count ? cellAt(i * RANGE).number : ''
    const last = count > 0 ? cellAt(Math.min(count, i * RANGE + RANGE) - 1).number : ''
    return `${first}–${last}`
  }

  let rangeControl: ReactNode = null
  if (rangeCount > 0) {
    const pills: ReactNode[] = allowAll
      ? [
          <button key="all" type="button" className="range-pill" aria-pressed={picked === null} onClick={() => choose(null)}>
            <Trans>All</Trans>
          </button>,
        ]
      : []
    if (rangeCount <= 8) {
      for (let i = 0; i < rangeCount; i++) {
        const yours = i === yourRange && hereIndex >= 0
        pills.push(
          <button
            key={i}
            type="button"
            className="range-pill tnum"
            aria-pressed={picked === i}
            onClick={() => choose(i)}
            data-tip={yours ? t`Your range` : undefined}
          >
            {rangeLabel(i)}
            {yours && (
              <>
                <span className="yours-dot" aria-hidden />
                <VisuallyHidden>
                  , <Trans>your range</Trans>
                </VisuallyHidden>
              </>
            )}
          </button>,
        )
      }
    } else {
      const yours = stepAt === yourRange && hereIndex >= 0
      pills.push(
        <span key="stepper" className="stepper" role="group" aria-label={t`Chapter range`}>
          <button
            type="button"
            aria-label={t`Previous range`}
            disabled={stepAt === 0}
            onClick={() => choose(Math.max(0, stepAt - 1))}
          >
            <IconChevronLeft size={13} />
          </button>
          <button type="button" className="stepper-label tnum" aria-pressed={picked === stepAt} onClick={() => choose(stepAt)}>
            {rangeLabel(stepAt)}
            {yours && (
              <span className="yours-tag">
                <Trans>your range</Trans>
              </span>
            )}
          </button>
          <button
            type="button"
            aria-label={t`Next range`}
            disabled={stepAt === rangeCount - 1}
            onClick={() => choose(Math.min(rangeCount - 1, stepAt + 1))}
          >
            <IconChevronRight size={13} />
          </button>
        </span>,
      )
    }
    rangeControl = <div className="cmap-ranges">{pills}</div>
  }

  const gapCount = chapterCells.filter((c) => c.kind === 'gap').length + gapMissing
  const firstShown = shown[0]?.number ?? ''
  const lastShown = shown[shown.length - 1]?.number ?? ''
  const { readCount, readTotal, diskHave, diskTotal, diskComplete, diskWanted, missingWanted, notWanted } = figures

  return (
    <div className="cmap-host">
      <div className="cmap-top">
        {here ? (
          <button
            type="button"
            className="you-btn"
            onClick={() => {
              if (rangeCount > 0 && picked !== yourRange) choose(yourRange)
              setFocusKey((n) => n + 1)
              setJumpPulse((n) => n + 1)
            }}
          >
            <CellSwatch kind={here.kind} />
            {here.kind === 'current' ? (
              <Trans>You are at {hereTitle}</Trans>
            ) : readCount ? (
              <Trans>Next is {hereTitle}</Trans>
            ) : (
              <Trans>Start at {hereTitle}</Trans>
            )}
            {herePage !== null && (
              <span className="you-sub tnum">
                {' '}
                · <Trans>p. {herePage}</Trans>
              </span>
            )}
          </button>
        ) : allRead ? (
          <span className="you-line">
            <IconCircleCheck size={16} aria-hidden />
            <Plural value={count} one="The one chapter is read" other="All # read" />
          </span>
        ) : null}
      </div>
      {rangeControl}
      <div
        ref={setBox}
        className="cmap-box"
        data-scroll={scrolls || undefined}
      >
        {chapters ? (
          <ChapterMapGrid
            cells={shown}
            geometry={geometry}
            label={shown.length > 0 ? t`Chapters ${firstShown} to ${lastShown}, of ${count}` : t`Chapters`}
            onActivate={onActivate}
            pulseKey={pulseKey + jumpPulse}
            focusKey={focusKey}
          />
        ) : listState(chaptersQuery) === 'pending' || progressPending ? (
          <div className="cmap-loading" aria-hidden />
        ) : (
          <ListError
            title={t`Couldn't load the chapter map`}
            error={chaptersQuery.error}
            onRetry={chaptersQuery.refetch}
            retrying={chaptersQuery.isFetching}
          />
        )}
      </div>
      <div className="run-keys">
        {/* The bars' own totals: the map's pink can be more, since it also marks chapters read elsewhere. */}
        {readCount !== null && readTotal > 0 && (
          <span className="run-key">
            <CellSwatch kind="read" />
            <Trans>Read</Trans>
            <b className="tnum">
              <Trans>
                {readCount} of {readTotal} downloaded
              </Trans>
            </b>
          </span>
        )}
        <span className="run-key">
          <CellSwatch kind="disk" />
          <Trans>On disk</Trans>
          <b className="tnum">
            {diskWanted ? (
              <Trans>
                {diskHave} of {diskTotal} wanted
              </Trans>
            ) : (
              <Trans>
                {diskHave} of {diskTotal}
              </Trans>
            )}
          </b>
          {diskComplete && <IconCircleCheck size={16} className="hero-bar-done" aria-hidden />}
        </span>
        {missingWanted > 0 && (
          <span className="run-key">
            <span className="hero-wanted tnum">
              <Plural value={missingWanted} one="# wanted" other="# wanted" />
            </span>
          </span>
        )}
        {notWanted > 0 && (
          <span className="run-key run-key-quiet">
            <CellSwatch kind="skipped" />
            <span className="tnum">
              <Plural value={notWanted} one="# not wanted" other="# not wanted" />
            </span>
          </span>
        )}
        {gapCount > 0 && (
          <span className="run-key run-key-quiet">
            <CellSwatch kind="gap" />
            <span className="tnum">
              <Plural value={gapCount} one="# not at any source" other="# not at any source" />
            </span>
          </span>
        )}
      </div>
      {popover && (
        <CellPopover
          anchor={popover.el}
          cell={popover.cell}
          primary={popover.cell.opens !== null}
          actionLabel={<CellActionLabel action={popover.cell.opens !== null ? 'open' : 'chapters'} />}
          action={() => act(popover.cell)}
          onClose={closePopover}
        />
      )}
    </div>
  )
}
