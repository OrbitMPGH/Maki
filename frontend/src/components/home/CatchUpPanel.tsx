import { useEffect, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from 'react'
import { Link } from 'react-router-dom'
import { ActionIcon, Button } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { useCatchUp } from '../../api/home'
import type { HomeCatchUp } from '../../api/hooks'
import { reduceMotion } from '../../lib/a11yPrefs'
import { IconBook, IconCircleCheckFilled, IconGripVertical, IconPlus } from '../../lib/icons'
import { DUR, pacedMs } from '../../lib/motion'
import { inSitting, leftIn, nextInSitting, secondsOf, startSitting, useSitting, type SittingSeries } from '../../lib/sitting'
import { chapterSpan, lengthText, minutesOf } from '../../lib/sittingText'
import { useOpenable } from '../../pwa/useOpenable'
import { ListState } from '../ui/ListState'
import { Note } from '../ui/Note'
import { Reflow } from '../ui/Reflow'
import { SeriesLine } from '../ui/SeriesLine'
import { CatchUpWaiting } from './CatchUpWaiting'
import { addedCount, amountsFor, catchUpRows, defaultAmount, fillRows, type CatchUpAmount, type CatchUpRow } from './catchUpFill'

const AMOUNT_KEY = 'maki-catch-up-amount'

function keptAmount(): string | null {
  try {
    return localStorage.getItem(AMOUNT_KEY)
  } catch {
    return null
  }
}

function keepAmount(amount: CatchUpAmount) {
  try {
    localStorage.setItem(AMOUNT_KEY, amount)
  } catch {
    // Blocked storage: the choice lasts as long as the panel.
  }
}

/** A number that runs from the old value to the new one. */
function useFilled(value: number): number {
  const [shown, setShown] = useState(value)
  const from = useRef(value)
  useEffect(() => {
    const start = from.current
    if (start === value) return
    if (reduceMotion()) {
      from.current = value
      setShown(value)
      return
    }
    const began = performance.now()
    const length = pacedMs(DUR.slow)
    let frame = requestAnimationFrame(function step(now) {
      const part = Math.min(1, Math.max(0, (now - began) / length))
      from.current = Math.round(start + (value - start) * (1 - (1 - part) ** 3))
      setShown(from.current)
      if (part < 1) frame = requestAnimationFrame(step)
    })
    return () => cancelAnimationFrame(frame)
  }, [value])
  return shown
}

function Minutes({ seconds }: { seconds: number | null }) {
  return seconds === null ? null : <span className="catch-up-minutes">{lengthText(minutesOf(seconds))}</span>
}

export default function CatchUpPanel({
  view,
  title,
  catchUp,
  onView,
  onClose,
}: {
  /** A sitting left unfinished, or a new list. */
  view: 'left' | 'list'
  /** Null where the frame around it has the title. */
  title: string | null
  /** What Home knows of the list before it is here. */
  catchUp: HomeCatchUp | null | undefined
  onView: (view: 'left' | 'list') => void
  onClose: () => void
}) {
  // A sheet has the buttons at its bottom, where every dialog has them.
  const foot = title === null ? 'modal-footer catch-up-foot' : 'catch-up-foot'
  return (
    <div className="catch-up">
      {title && <h3 className="catch-up-title">{title}</h3>}
      {view === 'left' ? <LeftSitting foot={foot} onNew={() => onView('list')} onClose={onClose} /> : <NewSitting catchUp={catchUp} foot={foot} onClose={onClose} />}
    </div>
  )
}

function LeftSitting({ foot, onNew, onClose }: { foot: string; onNew: () => void; onClose: () => void }) {
  const state = useSitting()
  const { sitting } = state
  const usable = useOpenable()
  const rows = leftIn(sitting)
  const current = sitting?.current ?? null
  const target =
    current !== null && inSitting(sitting, current) && !sitting!.done.includes(current) && usable(current)
      ? current
      : (nextInSitting(state, current ?? -1, usable)?.chapter.id ?? null)
  const seconds = secondsOf(rows.flatMap((s) => s.chapters))
  const length = seconds === null ? '' : lengthText(minutesOf(seconds))
  return (
    <>
      <div className="catch-up-list">
        {rows.map((row) => (
          <SeriesLine
            key={row.id}
            className="catch-up-row"
            link={false}
            coverUrl={row.coverUrl}
            title={row.title}
            titleLines={1}
            meta={[chapterSpan(row.chapters)]}
            end={<Minutes seconds={secondsOf(row.chapters)} />}
          />
        ))}
      </div>
      <div className={foot}>
        {target === null ? (
          <Note>
            <Trans>None of these chapters is saved on this device.</Trans>
          </Note>
        ) : (
          <Button component={Link} to={`/read/${target}`} fullWidth leftSection={<IconBook size={16} />} onClick={onClose}>
            {seconds === null ? <Trans>Go on</Trans> : <Trans>Go on, about {length}</Trans>}
          </Button>
        )}
        <Button variant="subtle" color="var(--neutral)" size="xs" onClick={onNew}>
          <Trans>Make a new list</Trans>
        </Button>
      </div>
    </>
  )
}

function NewSitting({ catchUp, foot, onClose }: { catchUp: HomeCatchUp | null | undefined; foot: string; onClose: () => void }) {
  const { t } = useLingui()
  const query = useCatchUp()
  const usable = useOpenable()
  const rows = useMemo(() => catchUpRows(query.data?.series ?? [], usable), [query.data, usable])
  // Not ListState's own skeleton, which waits before it shows: the one from while the code loaded stands here already.
  const waiting = <CatchUpWaiting view="list" rows={catchUp?.series ?? 0} catchUp={catchUp} foot={foot} />
  if (query.isPending) return waiting
  return (
    <ListState
      query={query}
      count={rows.length}
      skeleton={waiting}
      errorTitle={t`Could not load the chapters to read`}
      empty={
        <Note tone="neutral">
          <Trans>There is nothing to read here right now.</Trans>
        </Note>
      }
    >
      {/* A new answer while it is open starts the list again only when it has other series in it. */}
      <Picker key={rows.map((r) => r.id).join()} rows={rows} foot={foot} onClose={onClose} />
    </ListState>
  )
}

/** Those that are in come first. Within each part the order stays. */
const inFirst = (order: number[], taken: Map<number, number>) => [
  ...order.filter((id) => taken.get(id)! > 0),
  ...order.filter((id) => !(taken.get(id)! > 0)),
]

function Picker({ rows, foot, onClose }: { rows: CatchUpRow[]; foot: string; onClose: () => void }) {
  const { t } = useLingui()
  const amounts = useMemo(() => amountsFor(rows), [rows])
  const [amount, setAmount] = useState(() => defaultAmount(rows, keptAmount()))
  const fill = useMemo(() => fillRows(rows, amount), [rows, amount])
  const [order, setOrder] = useState(() => inFirst(rows.map((r) => r.id), fill))
  // What was ticked by hand, over what the time picked.
  const [byHand, setByHand] = useState<ReadonlyMap<number, boolean>>(new Map())

  const byId = useMemo(() => new Map(rows.map((r) => [r.id, r])), [rows])
  const takenOf = (row: CatchUpRow) => {
    const picked = byHand.get(row.id) ?? fill.get(row.id)! > 0
    return picked ? fill.get(row.id)! || addedCount(row) : 0
  }
  const pick = (next: CatchUpAmount) => {
    setAmount(next)
    keepAmount(next)
    // A series left out stays out; one added was added to the other time.
    setByHand(new Map([...byHand].filter(([, on]) => !on)))
    const filled = fillRows(rows, next)
    setOrder(inFirst(order, new Map([...filled].map(([id, n]) => [id, byHand.get(id) === false ? 0 : n]))))
  }

  const picked = order
    .map((id) => byId.get(id)!)
    .map((row): SittingSeries => ({ id: row.id, title: row.title, coverUrl: row.coverUrl, chapters: row.chapters.slice(0, takenOf(row)) }))
    .filter((s) => s.chapters.length > 0)
  const chapters = picked.flatMap((s) => s.chapters)
  const seconds = secondsOf(chapters)
  const length = lengthText(useFilled(seconds === null ? 0 : minutesOf(seconds)))
  const count = useFilled(chapters.length)
  const target = chapters[0]?.id ?? null

  // Whether it holds all there is to catch up on, which is what its end says.
  const anyNew = rows.some((r) => r.group === 'new')
  const whole = rows.every((r) => (anyNew && r.group !== 'new') || takenOf(r) === r.chapters.length)

  const newSeconds = secondsOf(rows.filter((r) => r.group === 'new').flatMap((r) => r.chapters))
  const newLength = newSeconds === null ? '' : lengthText(minutesOf(newSeconds))
  const nameOf = (a: CatchUpAmount) => {
    if (a === 'new') return newSeconds === null ? t`Everything new` : t`Everything new, ${newLength}`
    if (a === '60') return t`1 hour`
    if (!a.startsWith('c')) return t`${a} min`
    return plural(Number(a.slice(1)), { one: '# chapter', other: '# chapters' })
  }

  return (
    <>
      <div className="catch-up-amounts" role="group" aria-label={t`How long have you got?`}>
        {amounts.map((a) => (
          <button key={a} type="button" className="home-pill" aria-pressed={a === amount} onClick={() => pick(a)}>
            {nameOf(a)}
          </button>
        ))}
      </div>
      <Rows
        rows={order.map((id) => byId.get(id)!)}
        takenOf={takenOf}
        onOrder={setOrder}
        onToggle={(row) => setByHand(new Map(byHand).set(row.id, takenOf(row) === 0))}
      />
      <div className={foot}>
        {target === null ? (
          <Button fullWidth disabled leftSection={<IconBook size={16} />}>
            <Trans>Start</Trans>
          </Button>
        ) : (
          <Button
            component={Link}
            to={`/read/${target}`}
            fullWidth
            leftSection={<IconBook size={16} />}
            onClick={() => {
              startSitting(picked, whole)
              onClose()
            }}
          >
            {seconds === null ? (
              plural(count, { one: 'Start, # chapter', other: 'Start, # chapters' })
            ) : (
              <Trans>Start, about {length}</Trans>
            )}
          </Button>
        )}
      </div>
    </>
  )
}

interface Held {
  id: number
  /** What scrolls: the list itself, or the sheet around it. */
  scroller: HTMLElement
  /** Every row as it lay when this one was picked up. */
  boxes: { id: number; top: number; height: number }[]
  from: number
  to: number
  startY: number
  startScroll: number
  offset: number
}

/** The list scrolls when a row is held this near its edge, by this much for each move of the pointer. */
const EDGE = 28
const EDGE_STEP = 8

function scrollerOf(list: HTMLElement): HTMLElement {
  for (let el: HTMLElement | null = list; el; el = el.parentElement) {
    if (el.scrollHeight > el.clientHeight && /auto|scroll/.test(getComputedStyle(el).overflowY)) return el
  }
  return list
}

function Rows({
  rows,
  takenOf,
  onOrder,
  onToggle,
}: {
  rows: CatchUpRow[]
  takenOf: (row: CatchUpRow) => number
  onOrder: (order: number[]) => void
  onToggle: (row: CatchUpRow) => void
}) {
  const { t } = useLingui()
  const listRef = useRef<HTMLDivElement>(null)
  const [held, setHeld] = useState<Held | null>(null)
  const order = rows.map((r) => r.id)

  const moved = (from: number, to: number) => {
    const next = [...order]
    next.splice(to, 0, ...next.splice(from, 1))
    return next
  }

  // Moved by the keyboard: React may take the row out and put it back, and the focus with it.
  const refocus = useRef<number | null>(null)
  useLayoutEffect(() => {
    if (refocus.current === null) return
    const grip = listRef.current?.querySelector<HTMLElement>(`[data-reflow="series:${refocus.current}"] .catch-up-grip`)
    refocus.current = null
    grip?.focus()
  })
  const onGripKey = (event: KeyboardEvent, index: number) => {
    const to = event.key === 'ArrowUp' ? index - 1 : event.key === 'ArrowDown' ? index + 1 : -1
    if (to < 0 || to >= rows.length) return
    event.preventDefault()
    refocus.current = rows[index].id
    onOrder(moved(index, to))
  }

  const pickUp = (event: PointerEvent<HTMLButtonElement>, index: number) => {
    const list = listRef.current
    if (event.button !== 0 || !list) return
    event.currentTarget.setPointerCapture(event.pointerId)
    const boxes = [...list.querySelectorAll<HTMLElement>('.catch-up-row')].map((el, i) => ({
      id: rows[i].id,
      top: el.offsetTop,
      height: el.offsetHeight,
    }))
    const scroller = scrollerOf(list)
    setHeld({
      id: rows[index].id,
      scroller,
      boxes,
      from: index,
      to: index,
      startY: event.clientY,
      startScroll: scroller.scrollTop,
      offset: 0,
    })
  }
  const follow = (event: PointerEvent) => {
    if (!held) return
    const { scroller } = held
    const frame = scroller.getBoundingClientRect()
    if (event.clientY < frame.top + EDGE) scroller.scrollTop -= EDGE_STEP
    else if (event.clientY > frame.bottom - EDGE) scroller.scrollTop += EDGE_STEP
    const own = held.boxes[held.from]
    const last = held.boxes[held.boxes.length - 1]
    const offset = Math.min(
      last.top + last.height - own.top - own.height,
      Math.max(-own.top, event.clientY - held.startY + scroller.scrollTop - held.startScroll),
    )
    const middle = own.top + offset + own.height / 2
    const to = held.boxes.filter((box, i) => i !== held.from && box.top + box.height / 2 < middle).length
    setHeld({ ...held, offset, to })
  }
  const drop = () => {
    if (!held) return
    setHeld(null)
    if (held.to !== held.from) onOrder(moved(held.from, held.to))
  }

  const shiftOf = (index: number): number => {
    if (!held) return 0
    if (index === held.from) return held.offset
    const height = held.boxes[held.from].height
    if (index > held.from && index <= held.to) return -height
    if (index < held.from && index >= held.to) return height
    return 0
  }

  return (
    <div ref={listRef} className="catch-up-list" data-sorting={held ? '' : undefined}>
      <Reflow within={listRef} kind="row" order={order.join()}>
        {rows.map((row, index) => {
          const { title } = row
          const taken = takenOf(row)
          const chapters = row.chapters.slice(0, taken || addedCount(row))
          const shift = shiftOf(index)
          return (
            <SeriesLine
              key={row.id}
              className="catch-up-row"
              data-reflow={`series:${row.id}`}
              data-out={taken === 0 || undefined}
              data-held={held?.id === row.id || undefined}
              style={shift === 0 ? undefined : { transform: `translateY(${shift}px)` }}
              link={false}
              lead={
                <button
                  type="button"
                  className="catch-up-grip"
                  aria-label={t`Move ${title}`}
                  aria-keyshortcuts="ArrowUp ArrowDown"
                  onKeyDown={(event) => onGripKey(event, index)}
                  onPointerDown={(event) => pickUp(event, index)}
                  onPointerMove={follow}
                  onPointerUp={drop}
                  onPointerCancel={() => setHeld(null)}
                >
                  <IconGripVertical size={16} />
                </button>
              }
              coverUrl={row.coverUrl}
              title={title}
              titleLines={1}
              meta={[chapterSpan(chapters)]}
              end={
                <>
                  <Minutes seconds={secondsOf(chapters)} />
                  <ActionIcon
                    variant="subtle"
                    color={taken > 0 ? undefined : 'var(--neutral)'}
                    aria-label={taken > 0 ? t`Leave out ${title}` : t`Add ${title}`}
                    onClick={() => onToggle(row)}
                  >
                    {taken > 0 ? <IconCircleCheckFilled size={18} /> : <IconPlus size={18} />}
                  </ActionIcon>
                </>
              }
            />
          )
        })}
      </Reflow>
    </div>
  )
}
