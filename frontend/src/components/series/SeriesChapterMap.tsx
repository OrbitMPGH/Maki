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

/** A cell's state in words, for its tooltip, its label and the popover. */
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

const RANGE = 100
const READABLE = new Set<CellKind>(['read', 'current', 'next', 'disk', 'unread'])

/** The Progress card's figures, so the legend reads the same numbers as the bars it replaces. */
export interface MapFigures {
  readCount: number | null
  diskHave: number
  diskTotal: number
  diskComplete: boolean
  missingWanted: number
  notWanted: number
}

function shortNumber(c: ChapterDto): string {
  if (c.number !== null) return String(c.number)
  if (c.volume !== null) return `V${c.volume}`
  return '·'
}

/**
 * The Progress card's chapter map: one cell per chapter row in the Chapters tab's order, plus one
 * per chapter MangaBaka lists past the sources' last. It loads the same chapter list and read state
 * the Chapters tab does, only once it is open.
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
  const { data: chapters } = useChapters(seriesId, open)
  const { data: progressRows } = useSeriesReadProgress(seriesId, open)

  const cells = useMemo<MapCell[]>(() => {
    if (!chapters) return []
    const progress = new Map((progressRows ?? []).map((p) => [p.chapterId, p]))
    const word = (kind: CellKind) => i18n._(CELL_WORDS[kind])
    const out: MapCell[] = chapters.map((c) => {
      const row = progress.get(c.id)
      const read = readStateOf(row).read
      const onDisk = c.hasFile && !c.fileMissing
      let kind: CellKind
      if (continueAt?.chapterId === c.id) kind = continueAt.page > 0 ? 'current' : 'next'
      else if (read) kind = 'read'
      else if (onDisk) kind = 'disk'
      else if (c.delistedAt) kind = 'gap'
      else if (c.wanted) kind = 'wanted'
      else kind = 'skipped'
      const name = chapterLabel(c)
      const number = c.number
      const page = continueAt && continueAt.chapterId === c.id && continueAt.page > 0 ? continueAt.page + 1 : null
      const pages = row?.pageCount ?? 0
      const where = kind === 'current' || kind === 'next' ? (onDisk ? word('disk') : null) : word(kind)
      const parts = [name, where, kind === 'next' ? word('next') : null].filter(Boolean)
      let tip = parts.join(' · ')
      if (page !== null) tip = pages > 0 ? t`${tip} · page ${page} of ${pages}` : t`${tip} · page ${page}`
      const spoken = number !== null ? t`Chapter ${number}` : name
      const state = word(kind)
      let label = t`${spoken}, ${state}`
      if (page !== null) label = pages > 0 ? t`${label}, page ${page} of ${pages}` : t`${label}, page ${page}`
      return { key: String(c.id), chapterId: c.id, number: shortNumber(c), kind, tip, label }
    })
    if (sourceGap) {
      for (let i = 1; i <= sourceGap.missing; i++) {
        const number = Math.floor(sourceGap.highest) + i
        const name = houseChapterLabel(number)
        const state = word('gap')
        out.push({
          key: `gap-${number}`,
          chapterId: null,
          number: String(number),
          kind: 'gap',
          tip: `${name} · ${state}`,
          label: t`Chapter ${number}, ${state}`,
        })
      }
    }
    return out
    // `i18n.locale` re-renders the words when the language changes.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [chapters, progressRows, continueAt, sourceGap, i18n.locale, t])

  const count = cells.length
  const hereIndex = cells.findIndex((c) => c.kind === 'current' || c.kind === 'next')
  const rangeCount = count > RANGE ? Math.ceil(count / RANGE) : 0
  const yourRange = hereIndex >= 0 ? Math.floor(hereIndex / RANGE) : 0
  // Above 300 chapters the map opens on the range you are in; "All" stays one pill away.
  const [range, setRange] = useState<{ seriesId: number; value: number | null; step: number } | null>(null)
  const picked =
    range?.seriesId === seriesId ? range.value : rangeCount > 0 && count > 300 ? yourRange : null
  const stepAt = range?.seriesId === seriesId ? range.step : picked ?? yourRange
  const choose = (value: number | null) =>
    setRange({ seriesId, value, step: value ?? stepAt })

  const shown = picked === null ? cells : cells.slice(picked * RANGE, picked * RANGE + RANGE)
  const [boxRef, width] = useBoxWidth<HTMLDivElement>()
  const geometry = mapGeometry(width || 320, shown.length, 'series', picked !== null, phone)
  const scrolls = picked === null && count > 300 && !phone

  // The box's height animates when the range changes. `natural` is its height after the last
  // render, read before this one's layout replaces it.
  const box = useRef<HTMLDivElement | null>(null)
  const natural = useRef(0)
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
      if (READABLE.has(cell.kind) && cell.chapterId !== null) navigate(`/read/${cell.chapterId}`)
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

  const here = hereIndex >= 0 ? cells[hereIndex] : null
  const firstUnread = cells.length > 0 && cells.every((c) => c.kind === 'read')
  const hereNumber = here?.number ?? ''
  const herePage = continueAt && continueAt.page > 0 ? continueAt.page + 1 : null

  const rangeLabel = (i: number) => {
    const first = cells[i * RANGE]?.number ?? ''
    const last = cells[Math.min(count, i * RANGE + RANGE) - 1]?.number ?? ''
    return `${first}–${last}`
  }

  let rangeControl: ReactNode = null
  if (rangeCount > 0) {
    const pills: ReactNode[] = [
      <button key="all" type="button" className="range-pill" aria-pressed={picked === null} onClick={() => choose(null)}>
        <Trans>All</Trans>
      </button>,
    ]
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

  const gapCount = cells.filter((c) => c.kind === 'gap').length
  // Read counts the cells, so it agrees with the pink on the map; it can pass the bars' figure,
  // which counts only chapters still on disk.
  const readCells = cells.filter((c) => c.kind === 'read').length
  const chapterRows = chapters?.length ?? 0
  const { readCount, diskHave, diskTotal, diskComplete, missingWanted, notWanted } = figures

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
              <Trans>You are at Ch. {hereNumber}</Trans>
            ) : readCount ? (
              <Trans>Next is Ch. {hereNumber}</Trans>
            ) : (
              <Trans>Start at Ch. {hereNumber}</Trans>
            )}
            {herePage !== null && (
              <span className="you-sub tnum">
                {' '}
                · <Trans>p. {herePage}</Trans>
              </span>
            )}
          </button>
        ) : firstUnread ? (
          <span className="you-line">
            <IconCircleCheck size={16} aria-hidden />
            <Plural value={count} one="The one chapter is read" other="All # read" />
          </span>
        ) : null}
      </div>
      {rangeControl}
      <div
        ref={(el) => {
          box.current = el
          boxRef(el)
        }}
        className="cmap-box"
        data-scroll={scrolls || undefined}
      >
        {chapters ? (
          <ChapterMapGrid
            cells={shown}
            geometry={geometry}
            label={
              shown.length > 0
                ? t`Chapters ${shown[0].number} to ${shown[shown.length - 1].number}, of ${count}`
                : t`Chapters`
            }
            onActivate={onActivate}
            pulseKey={pulseKey + jumpPulse}
            focusKey={focusKey}
          />
        ) : (
          <div className="cmap-loading" aria-hidden />
        )}
      </div>
      <div className="run-keys">
        {readCount !== null && chapterRows > 0 && (
          <span className="run-key">
            <CellSwatch kind="read" />
            <Trans>Read</Trans>
            <b className="tnum">
              {readCells} / {chapterRows}
            </b>
          </span>
        )}
        <span className="run-key">
          <CellSwatch kind="disk" />
          <Trans>On disk</Trans>
          <b className="tnum">
            {diskHave} / {diskTotal}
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
          state={capitalise(popover.cell.tip.split(' · ').slice(1).join(' · '))}
          primary={READABLE.has(popover.cell.kind) && popover.cell.chapterId !== null}
          actionLabel={<CellActionLabel readable={READABLE.has(popover.cell.kind) && popover.cell.chapterId !== null} />}
          action={() => act(popover.cell)}
          onClose={closePopover}
        />
      )}
    </div>
  )
}

function capitalise(s: string) {
  return s.charAt(0).toLocaleUpperCase() + s.slice(1)
}
