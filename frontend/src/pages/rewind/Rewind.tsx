import '../../styles/rewind-dark.css'
import '../../styles/rewind.css'
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { useProps, type PortalProps } from '@mantine/core'
import { t as now } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import type { RewindDto } from '../../api/rewind'
import { formatLongMonthYear } from '../../format'
import { IconBrandMark } from '../../components/IconBrandMark'
import { IconArrowBackUp, IconChevronLeft, IconChevronRight, IconHome, IconX } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { useModalHistory } from '../../lib/useModalHistory'
import { Engine } from './flight/engine'
import { css } from './flight/math'
import type { PageId } from './pages'
import { readPalette } from './palette'
import { loadFonts } from './covers'
import { hangPictures, marksIn, shelvesFor } from './pictures'
import type { Origin } from './player'
import { Player } from './player'
import { runRace } from './race'
import type { Scene, StopDef } from './scene'
import { layersOf } from './scene'
import { readerType } from './scenes/type'
import { pageText } from './texts'
import { Ui } from './ui'
import type { Wall } from './wall'
import { buildWall } from './wall'
import { mostPieces, roomOf, smallScreen } from './window'
import type { RewindYear } from './year'
import { readYear } from './year'

export interface RewindProps {
  data: RewindDto
  back: 'home' | 'stats'
  origin: Origin
  /** The page to go on with, from an earlier visit. */
  startAt?: string | null
  /** Everything is drawn and the window starts to grow. */
  onReady?: () => void
  /** The page to go on with another time, if there is one, and whether they got as far as the card. */
  onLeave?: (page: string | null, watched: boolean) => void
  onClosed: () => void
}

interface Shown {
  scene: Scene
  stops: StopDef[]
  /** Counts the times the pages were laid out: their elements are new each time. */
  turn: number
}

export function Rewind({ data, back, origin, startAt = null, onReady, onLeave, onClosed }: RewindProps) {
  const { t, i18n } = useLingui()
  const overlayRef = useRef<HTMLDivElement>(null)
  const stageRef = useRef<HTMLDivElement>(null)
  const partsRef = useRef<Record<string, HTMLElement | null>>({})
  const part = (key: string) => (n: HTMLElement | null) => {
    partsRef.current[key] = n
  }
  const player = useRef<Player | null>(null)
  const [shown, setShown] = useState<Shown | null>(null)
  const [at, setAt] = useState(1)
  const [open, setOpen] = useState(true)
  const [plain, setPlain] = useState(false)
  const opened = useRef(false)
  const watched = useRef(false)
  const calls = useRef({ onReady, onLeave, onClosed })
  useLayoutEffect(() => {
    calls.current = { onReady, onLeave, onClosed }
  })

  const leave = useCallback(() => {
    if (opened.current) return player.current?.leave()
    // Back while the covers still load: nothing to fly back from yet.
    setOpen(false)
    calls.current.onClosed()
  }, [])
  useModalHistory(open, leave)

  // A kept page (KeptPages) hides what stands in a host of its own, and that is all it does: without the close,
  // Rewind would start again by itself on the way back. StrictMode's second mount comes before the microtask.
  const { target: host } = useProps('Portal', null, {} as PortalProps)
  const away = useRef(false)
  useEffect(() => {
    away.current = false
    return () => {
      away.current = true
      queueMicrotask(() => {
        if (away.current) calls.current.onClosed()
      })
    }
  }, [])

  // Read once: what is shown is the year as it was when Rewind was opened.
  const given = useRef({ data, back, origin, startAt })
  const locale = i18n.locale
  useEffect(() => {
    const stage = stageRef.current
    const parts = partsRef.current
    const pieces = parts.pieces
    if (!stage || !pieces) return
    const { data: dto, back: place, origin: from } = given.current
    const quit = new AbortController()
    const phone = smallScreen()
    const year = readYear(dto, mostPieces())
    const race = runRace(year)
    const layers = layersOf(year, race)
    const pal = readPalette(stage)
    stage.style.setProperty('--rewind-deep', css(pal.deep))
    const ui = new Ui({ genre: 0, time: 0, habit: 0, date: -1, guess: -1, seam: year.seam, flipped: false, saved: 'idle' })
    // A canvas gives its context once, so each run brings its own.
    const canvas = document.createElement('canvas')
    canvas.setAttribute('aria-hidden', 'true')
    pieces.append(canvas)
    const eng = new Engine(canvas, shelvesFor(layers, phone))
    setPlain(eng.plain)
    const walls = new Map<boolean, Wall>()
    const wall = (narrow: boolean) => {
      let w = walls.get(narrow)
      if (!w) {
        w = buildWall(year, narrow)
        walls.set(narrow, w)
      }
      return w
    }
    // Both ways round are worked out before it opens, so turning a phone does not wait.
    wall(roomOf(window.innerWidth, window.innerHeight).p)

    let turn = 0
    let laid = ''
    const size = () => `${stage.clientWidth} ${stage.clientHeight}`
    const lay = () => {
      const it = player.current
      if (!it || it.leaving) return
      turn += 1
      laid = size()
      setShown({ ...it.compose(), turn })
    }
    let timer = 0
    const watch = new ResizeObserver(() => {
      clearTimeout(timer)
      // It also reports once when it starts to watch.
      if (!opened.current || size() === laid) return
      timer = window.setTimeout(lay, 80)
    })

    const pictures = eng.plain
      ? loadFonts(pal).then(() => null)
      : hangPictures(eng, { year, layers, pal, marks: marksIn(parts.marks), type: readerType({ year }), phone }, quit.signal)
    void pictures
      .then((tone) => {
        if (quit.signal.aborted) return
        const el = (key: string) => parts[key] as HTMLElement
        player.current = new Player(
          {
            stage,
            veil: el('veil'),
            grounds: [el('g0'), el('g1')],
            under: el('under'),
            over: el('over'),
            hud: el('hud'),
            tip: el('tip'),
            marks: el('bar'),
            live: el('live'),
            nap: el('nap'),
          },
          eng,
          { year, race, wall, layers, pal, ui, tone, words: { back: place, counts: { chapters: dto.chapters, volumes: dto.volumes } } },
          from,
          {
            page: setAt,
            settled: (stop) => {
              if (stop.id === 'keep' || stop.id === 'bye') watched.current = true
            },
            leaving: (page) => {
              setOpen(false)
              calls.current.onLeave?.(page, watched.current)
            },
            closed: () => calls.current.onClosed(),
          },
        )
        lay()
        watch.observe(stage)
      })
      .catch((error: unknown) => {
        if (quit.signal.aborted) return
        console.error('Rewind could not be prepared', error)
        notifications.show({ color: 'var(--danger)', message: now`Rewind didn't load. Try again.` })
        calls.current.onClosed()
      })

    return () => {
      quit.abort()
      clearTimeout(timer)
      watch.disconnect()
      player.current?.dispose()
      player.current = null
      opened.current = false
      eng.dispose()
      canvas.remove()
    }
    // The pages are drawn in the language too, so another one starts over.
  }, [locale])

  useLayoutEffect(() => {
    const it = player.current
    if (!shown || !it) return
    it.adopt(shown.scene, shown.stops)
    if (opened.current) return
    opened.current = true
    overlayRef.current?.removeAttribute('data-waiting')
    calls.current.onReady?.()
    stageRef.current?.focus({ preventScroll: true })
    it.open(given.current.startAt)
  }, [shown])

  // Nothing behind it can be reached while it is open, and the focus goes back to where it came from.
  const showing = shown !== null
  useEffect(() => {
    if (!showing) return
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    const before = given.current.origin.opener?.() ?? opener
    const root = document.getElementById('root')
    const body = document.body.style.overflow
    if (root) root.inert = true
    document.body.style.overflow = 'hidden'
    // In the installed iOS app the shell's <main> is the scroller (lib/pageScroll.ts).
    const inner = document.documentElement.dataset.scroll === 'inner' ? document.getElementById('main') : null
    const main = inner?.style.overflow ?? ''
    if (inner) inner.style.overflow = 'hidden'
    return () => {
      if (root) root.inert = false
      document.body.style.overflow = body
      if (inner) inner.style.overflow = main
      before?.focus({ preventScroll: true })
    }
  }, [showing])

  const year: RewindYear | undefined = shown?.scene.year
  const last = shown ? shown.stops.length - 1 : 0
  const label = data.month === null ? String(data.year) : formatLongMonthYear(data.year, data.month)
  const go = (k: number) => player.current?.jump(k)
  return createPortal(
    <div ref={overlayRef} className="rewind-overlay" data-waiting="">
      <div className="rw-veil" ref={part('veil')} />
      <div
        ref={stageRef}
        className="rewind-stage rewind-dark"
        role="dialog"
        aria-modal="true"
        aria-label={t`${label} Rewind`}
        tabIndex={-1}
        data-plain={plain || undefined}
      >
        <div className="rw-ground" ref={part('g0')} />
        <div className="rw-ground" ref={part('g1')} />
        <div className="rw-layer" ref={part('under')}>
          {shown?.stops.map((s) => (
            <section key={`${s.id}-${shown.turn}`} className="rw-page" data-id={s.id} data-tone={s.ground ?? 'dark'} aria-hidden={s.id !== 'race' || undefined}>
              {s.under}
            </section>
          ))}
        </div>
        <div className="rw-pieces" ref={part('pieces')} />
        <div className="rw-layer" ref={part('over')}>
          {shown?.stops.map((s) => (
            <section key={`${s.id}-${shown.turn}`} className="rw-page" data-id={s.id} data-tone={s.ground ?? 'dark'}>
              {s.over}
              <div className="rw-pins" />
            </section>
          ))}
        </div>
        <div className="rw-hud" ref={part('hud')} aria-hidden>
          <b />
          <span />
        </div>
        <div className="rw-tip" ref={part('tip')} hidden aria-hidden>
          <b />
          <span />
        </div>
        <nav className="rw-marks rw-chrome" ref={part('bar')} aria-label={t`Pages of Rewind`}>
          {year &&
            shown?.stops.slice(2, -1).map((s, i) => (
              <button
                key={s.id}
                type="button"
                className="rw-mark"
                data-on={i + 2 <= at || undefined}
                aria-current={i + 2 === at ? 'step' : undefined}
                aria-label={pageText(s.id as PageId, year)}
                onClick={() => go(i + 2)}
              >
                <i />
              </button>
            ))}
        </nav>
        <button type="button" className="rw-frame rw-prev rw-chrome" hidden={at <= 1} aria-label={t`Previous page`} onClick={() => player.current?.prev()}>
          <IconChevronLeft size={22} />
        </button>
        <button
          type="button"
          className="rw-frame rw-next rw-chrome"
          aria-label={at < last ? t`Next page` : back === 'home' ? t`Back to Home` : t`Back to Stats`}
          onClick={() => player.current?.next()}
        >
          {at < last ? <IconChevronRight size={22} /> : back === 'home' ? <IconHome size={20} /> : <IconArrowBackUp size={20} />}
        </button>
        <button type="button" className="rw-frame rw-close rw-chrome" aria-label={t`Close Rewind`} onClick={leave}>
          <IconX size={20} />
        </button>
        <p className="rw-live" ref={part('live')} aria-live="polite" />
        <Marks host={part('marks')} nap={part('nap')} />
      </div>
    </div>,
    host instanceof HTMLElement ? host : document.body,
  )
}

/** The mascot in the moods the pictures need: they are drawn from these. */
function Marks({ host, nap }: { host: (n: HTMLElement | null) => void; nap: (n: HTMLElement | null) => void }) {
  return (
          <div hidden ref={host}>
        <span data-mood="awake">
          <IconBrandMark mood="awake" size={256} />
        </span>
        <span data-mood="asleep" ref={nap}>
          <IconBrandMark mood="asleep" size={256} />
        </span>
        <span data-mood="pleased">
          <IconBrandMark mood="pleased" size={256} />
        </span>
      </div>
  )
}
