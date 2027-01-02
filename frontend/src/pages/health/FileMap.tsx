import { memo, useEffect, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent, type RefObject } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { FileRun, SeriesMap, SeriesMapFile } from '../../api/health'
import { MAP_STATES, mapItems, mapState, STRIP_HEIGHT, stretches, stripMarks, stripPaths, type MapState } from '../../lib/healthMap'
import { useLabel } from '../../i18n-context'
import { fileLabel, FINDING_LABEL, groupCount } from './shared'

const STATE_LABEL: Record<MapState, MessageDescriptor> = {
  missing: msg`Missing`,
  damaged: msg`Damaged`,
  twice: msg`There twice`,
  other: msg`Other`,
  fine: msg`Fine`,
}

/** A few files keep marks this wide instead of filling the column, and many don't stretch over a wide one. */
const MARK_MAX_PX = 14
const STRIP_MAX_PX = 224

/** Every file of a series as a mark, in reading order. One drawing, however many there are. */
export const FileStrip = memo(function FileStrip({ runs }: { runs: FileRun[] }) {
  const { t } = useLingui()
  const { marks, width, paths } = useMemo(() => {
    const marks = stripMarks(runs)
    return { marks: marks.length, ...stripPaths(marks) }
  }, [runs])
  const words = stretches(runs).map(({ group, count, first, last }) => {
    const files = groupCount(group, count)
    if (first === undefined) return files
    return first === last ? t`${files}, chapter ${first}` : t`${files}, chapters ${first} to ${last}`
  })
  return (
    <svg
      className="health-strip"
      role="img"
      aria-label={words.length > 0 ? words.join('. ') : t`Fine`}
      viewBox={`0 0 ${width} ${STRIP_HEIGHT}`}
      preserveAspectRatio="none"
      style={{ maxWidth: Math.min(marks * MARK_MAX_PX, STRIP_MAX_PX) }}
    >
      {paths.map(([state, d]) => (
        <path key={state} d={d} data-state={state} />
      ))}
    </svg>
  )
})

const Square = memo(function Square({
  file,
  stop,
  open,
  selected,
}: {
  file: SeriesMapFile
  stop: boolean
  open: boolean
  selected: boolean
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { number, numberEnd } = file
  const label = fileLabel(file)
  const name = file.relativePath.split(/[\\/]/).at(-1)
  const text = number == null ? (label ?? '?') : numberEnd == null || numberEnd === number ? `${number}` : `${number}–${numberEnd}`
  const state = mapState(file.group)
  const what = file.kinds.length > 0 ? file.kinds.map((kind) => renderLabel(FINDING_LABEL[kind] ?? kind)).join(', ') : renderLabel(STATE_LABEL.fine)
  return (
    <button
      type="button"
      className="health-square"
      data-file={file.id}
      data-state={state}
      data-wide={text.length > 5 || undefined}
      data-selected={selected || undefined}
      data-tip={label ? undefined : name}
      aria-current={open ? 'true' : undefined}
      aria-label={[label ?? name, what, selected ? t`selected` : null].filter(Boolean).join(', ')}
      tabIndex={stop ? 0 : -1}
    >
      {text}
    </button>
  )
})

/** The square above or below one, by where the rows of squares broke. */
function across(squares: HTMLElement[], from: number, down: boolean): number {
  const here = squares[from].getBoundingClientRect()
  const middle = here.left + here.width / 2
  let best = -1
  let row = 0
  let away = 0
  for (let i = from + (down ? 1 : -1); i >= 0 && i < squares.length; i += down ? 1 : -1) {
    const box = squares[i].getBoundingClientRect()
    if (Math.abs(box.top - here.top) < 1) continue
    if (best >= 0 && Math.abs(box.top - row) >= 1) break
    const off = Math.abs(box.left + box.width / 2 - middle)
    if (best < 0 || off < away) [best, row, away] = [i, box.top, off]
  }
  return best
}

/**
 * The files of one series as numbered squares. One tab stop: the arrow keys walk through them, Enter opens
 * a file in the details, Space and a press with a modifier key pick it.
 */
export function FileMap({
  map,
  open,
  selected,
  follows,
  reveal,
  onOpen,
  onPick,
}: {
  map: SeriesMap
  /** The file whose details are open. */
  open: number | null
  selected: ReadonlyMap<number, unknown>
  /** The details stand beside the list, so the arrow keys take them along. */
  follows: () => boolean
  /** A square to bring into view, named by whoever opened it from elsewhere. */
  reveal: RefObject<number | null>
  onOpen: (file: SeriesMapFile) => void
  onPick: (file: SeriesMapFile) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { files, title } = map
  const [unfolded, setUnfolded] = useState<ReadonlySet<number>>(new Set())
  const items = useMemo(() => mapItems(files, unfolded), [files, unfolded])
  const byId = useMemo(() => new Map(files.map((file) => [file.id, file])), [files])
  const [focused, setFocused] = useState<number | null>(null)
  const grid = useRef<HTMLDivElement>(null)
  /** The first file of a run that was just opened takes the focus its square had. */
  const toFocus = useRef<number | null>(null)

  const has = (id: number | null) =>
    id !== null && items.some((item) => ('fold' in item ? item.fold[0].id : item.file.id) === id)
  const firstBad = files.find((file) => file.listed) ?? files[0]
  const stop = has(focused) ? focused : has(open) ? open : (firstBad?.id ?? null)

  useEffect(() => {
    const id = toFocus.current ?? (reveal.current === open ? open : null)
    const square = id === null ? null : grid.current?.querySelector<HTMLElement>(`[data-file="${id}"]`)
    if (!square) return
    if (toFocus.current !== null) square.focus({ preventScroll: true })
    else square.scrollIntoView({ block: 'nearest' })
    toFocus.current = null
    reveal.current = null
  })

  const press = (event: MouseEvent<HTMLElement>) => {
    const square = (event.target as Element).closest<HTMLElement>('button')
    if (!square) return
    const id = Number(square.dataset.file ?? square.dataset.fold)
    setFocused(id)
    if (square.dataset.fold !== undefined) {
      toFocus.current = id
      setUnfolded((now) => new Set(now).add(id))
      return
    }
    const file = byId.get(id)
    if (!file) return
    if (event.ctrlKey || event.metaKey || event.shiftKey) onPick(file)
    else onOpen(file)
  }

  const onKeyDown = (event: KeyboardEvent<HTMLElement>) => {
    const square = (event.target as Element).closest<HTMLElement>('button')
    if (!square || !grid.current || event.altKey) return
    if (event.key === ' ') {
      const file = byId.get(Number(square.dataset.file))
      if (!file) return
      event.preventDefault()
      if (!event.repeat) onPick(file)
      return
    }
    if (event.ctrlKey || event.metaKey || event.shiftKey) return
    const squares = [...grid.current.querySelectorAll<HTMLElement>('button')]
    const from = squares.indexOf(square)
    const ahead = getComputedStyle(grid.current).direction === 'rtl' ? 'ArrowLeft' : 'ArrowRight'
    let to: number
    if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') to = from + (event.key === ahead ? 1 : -1)
    else if (event.key === 'ArrowUp' || event.key === 'ArrowDown') to = across(squares, from, event.key === 'ArrowDown')
    else if (event.key === 'Home') to = 0
    else if (event.key === 'End') to = squares.length - 1
    else return
    event.preventDefault()
    const next = squares[to]
    if (!next) return
    next.focus({ preventScroll: true })
    next.scrollIntoView({ block: 'nearest' })
    const file = byId.get(Number(next.dataset.file))
    setFocused(Number(next.dataset.file ?? next.dataset.fold))
    if (file && follows()) onOpen(file)
  }

  const present = MAP_STATES.filter((state) => files.some((file) => mapState(file.group) === state))
  const others = [...new Set(files.filter((file) => mapState(file.group) === 'other').map((file) => file.group))]
  return (
    <>
      <p className="health-map-hint">
        <Trans>Every square is a file. Press one to see its details.</Trans>
      </p>
      <div
        ref={grid}
        className="health-map"
        role="group"
        aria-label={t`Files of ${title}`}
        onClick={press}
        onKeyDown={onKeyDown}
        // Firefox presses a button when Space is let go.
        onKeyUp={(event) => event.key === ' ' && event.preventDefault()}
      >
        {items.map((item) => {
          if ('file' in item) {
            const { file } = item
            return (
              <Square key={file.id} file={file} stop={file.id === stop} open={file.id === open} selected={selected.has(file.id)} />
            )
          }
          const { fold } = item
          const { id } = fold[0]
          const from = fold[0].number ?? fold[0].volume
          const last = fold[fold.length - 1]
          const to = last.numberEnd ?? last.number ?? last.volumeEnd ?? last.volume
          const count = fold.length
          return (
            <button
              key={`fold${id}`}
              type="button"
              className="health-square"
              data-fold={id}
              data-state="fine"
              data-wide
              aria-label={from != null && to != null ? t`${from} to ${to}, ${count} fine files. Show each of them.` : t`${count} fine files. Show each of them.`}
              tabIndex={id === stop ? 0 : -1}
            >
              {from != null && to != null ? t`${from} to ${to}` : t`${count} fine`}
            </button>
          )
        })}
      </div>
      <ul className="health-legend" aria-label={t`What the colors mean`}>
        {[...present].sort((a, b) => Number(b === 'fine') - Number(a === 'fine')).map((state) => (
          <li key={state}>
            <span className="health-square" data-state={state} aria-hidden />
            {state === 'other' ? others.map((group) => renderLabel(FINDING_LABEL[group] ?? STATE_LABEL.other)).join(', ') : renderLabel(STATE_LABEL[state])}
          </li>
        ))}
      </ul>
    </>
  )
}
