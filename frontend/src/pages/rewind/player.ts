import { reduceMotion } from '../../lib/a11yPrefs'
import { formatNumber } from '../../format'
import { CINEMATIC, DUR, EASE_LOOP_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { motionPace } from '../../lib/motionPrefs'
import type { Camera } from './flight/camera'
import { camMix, camOf, zoom } from './flight/camera'
import type { Engine, Shade } from './flight/engine'
import type { Rgb } from './flight/math'
import { INOUT, LEAVE, OUT, clamp, css, mix, mixRgb, smooth } from './flight/math'
import type { Wipe } from './flight/pieces'
import { F, Leg, O, Shot, W, X } from './flight/pieces'
import type { Palette } from './palette'
import type { Race } from './race'
import { TAIL, MOST_LEADERS } from './race'
import type { Grip, HudMode, Layers, Opening, Pin, Scene, SceneWords, Slots, Stop, StopDef, Word } from './scene'
import { EXTRA, chaptersOf, isExtra, ix, penFor, pieceCount } from './scene'
import { counted } from './scenes/months'
import { OPENED, openingAt } from './scenes/year'
import { stopsOf } from './stops'
import type { Ui } from './ui'
import type { Wall } from './wall'
import type { WallView } from './window'
import { roomOf, windowCamera } from './window'
import type { RewindYear } from './year'

/**
 * The frame: keeps one place on one line through all pages, draws the picture and the words for that
 * place, and turns taps, keys, scrolling and swiping into moves along the line.
 */

/** Where Rewind grows out of, and shrinks back into. */
export interface Origin {
  /** The window on the page, in pixels of the viewport. Null when it is no longer there. */
  rect(): DOMRect | null
  radius: number
  /** What the focus goes back to, when that is not what had it. */
  opener?(): HTMLElement | null
  /** Something that already shows the wall: the picture in it goes on where it stood. */
  view?: WallView
  /** The words that lie over the window. They fade out as it grows and back in as it shrinks. */
  front?(): HTMLElement | null
  /** The last frame, on the way back into it, and how that was drawn. */
  done?(canvas: HTMLCanvasElement, rect: DOMRect, view: WallView): void
}

export interface Parts {
  stage: HTMLElement
  /** What darkens the page while the window grows over it. */
  veil: HTMLElement
  grounds: [HTMLElement, HTMLElement]
  under: HTMLElement
  over: HTMLElement
  hud: HTMLElement
  tip: HTMLElement
  marks: HTMLElement
  live: HTMLElement
  /** The sleeping ninja, for the one label that has no words. */
  nap: HTMLElement
}

export interface Base {
  year: RewindYear
  race: Race
  wall: (narrow: boolean) => Wall
  layers: Layers
  pal: Palette
  ui: Ui
  words: SceneWords
  /** The main colour of the most read cover. */
  tone: Rgb | null
}

export interface Listener {
  /** Nearer to this page than to any other. */
  page(at: number): void
  /** The flight there has ended, and its buttons work. */
  settled(stop: Stop): void
  /**
   * On the way out; `closed` follows once the window is back where it came from. `page` is the one that was
   * open or on its way, null while that is still the welcome.
   */
  leaving(page: string | null): void
  closed(): void
}

const WIPES: Record<Exclude<Wipe, 'fade' | 'dawn'>, (e: number) => string> = {
  left: (e) => `inset(0 0 0 ${((1 - e) * 100).toFixed(2)}%)`,
  right: (e) => `inset(0 ${((1 - e) * 100).toFixed(2)}% 0 0)`,
  up: (e) => `inset(${((1 - e) * 100).toFixed(2)}% 0 0 0)`,
  down: (e) => `inset(0 0 ${((1 - e) * 100).toFixed(2)}% 0)`,
  slant: (e) => {
    const x = mix(-30, 101, e)
    return `polygon(-1% 0, ${x + 29}% 0, ${x}% 100%, -1% 100%)`
  },
  back: (e) => {
    const x = mix(101, -30, e)
    return `polygon(${x + 29}% 0, 101% 0, 101% 100%, ${x}% 100%)`
  },
}
const HIDDEN = 'inset(0 0 0 100%)'

/** Which part of the width, left to right, already has the next ground at the top edge. */
function covered(way: Wipe, g: number, seam: number): [number, number] {
  if (g >= 1) return [0, 1]
  if (g <= 0) return [0, 0]
  const e = INOUT(g)
  switch (way) {
    case 'left':
      return [1 - e, 1]
    case 'dawn':
      return [mix(1, seam, e), 1]
    case 'right':
      return [0, e]
    case 'down':
      return [0, +(e > 0.02)]
    case 'up':
      return [0, +(e > 0.98)]
    case 'slant':
      return [0, (mix(-30, 101, e) + 29) / 100]
    case 'back':
      return [(mix(101, -30, e) + 29) / 100, 1]
    case 'fade':
      return [0, +(e > 0.5)]
  }
}

interface Drag {
  /** The page it began on, where it is, and how far it went. */
  p0: number
  at: number
  d: number
  /** How far it was pulled past the last page. */
  out: number
}

export class Player {
  private readonly parts: Parts
  private readonly eng: Engine
  private readonly base: Base
  private readonly on: Listener
  private readonly origin: Origin
  private sc: Scene | null = null
  private stops: Stop[] = []
  private legs: Leg[] = []
  private out = new Float32Array(0)
  private lay = new Int16Array(0)

  /** The place on the line, and where it is going. Every whole number is a page. */
  private p = 1
  private to = 1
  private rate = 1
  /** The speed itself is eased: 1 is the speed a way was made for. */
  private speed = 0
  /** Running back to the start. */
  private again: { from: number } | null = null
  /** 1 while the line runs backwards: then the words need longer to arrive. */
  private back = 0

  private raf = 0
  private last = 0
  private clock = 0
  private slow = 0
  private readonly warm = new Map<string, number>()
  private readonly want = new Map<string, number>()
  private readonly clocks = new Map<string, { v: number; ms: number }>()
  private pointer: [number, number] = [0, 0]
  private eased: [number, number] = [0, 0]

  private drag: Drag | null = null
  private touch: { x: number; y: number; on: boolean; upright: boolean } | null = null
  private grip: { it: Grip; id: number; at: [number, number]; far: number } | null = null
  /** A drag has just ended, so the click that follows it is none. */
  private moved = false
  private wheel = { timer: 0, block: false, last: 0 }

  private seen = -1
  private drawn: { clip?: string; tone?: Stop; marks?: string; at?: number; c0?: string; c1?: string } = {}
  /** Set while the window grows or shrinks, and when it is gone. */
  private growing: { raf: number } | null = null
  private left = false
  private shut = false
  private readonly offs: (() => void)[] = []

  constructor(parts: Parts, eng: Engine, base: Base, origin: Origin, on: Listener) {
    this.parts = parts
    this.eng = eng
    this.base = base
    this.origin = origin
    this.on = on
    this.clock = origin.view?.time ?? 0
    this.warm.set('seam', base.year.seam)
    this.want.set('seam', base.year.seam)
    eng.onRestored = () => this.wake()
    this.listen()
  }

  dispose(): void {
    this.shut = true
    cancelAnimationFrame(this.raf)
    if (this.growing) cancelAnimationFrame(this.growing.raf)
    clearTimeout(this.wheel.timer)
    for (const off of this.offs) off()
    this.eng.onRestored = null
  }

  // --- building for this window ---

  /** The pages for the size the stage has now. Their words have to be on the page before `adopt`. */
  compose(): { scene: Scene; stops: StopDef[] } {
    const { stage } = this.parts
    const { eng, base } = this
    const w = stage.clientWidth
    const h = stage.clientHeight
    const { p, ww } = roomOf(w, h)
    const u = p ? Math.min(h * 0.0062, w * 0.009) : Math.min(h * 0.01, w * 0.0062)
    const pad = p ? 20 : clamp(w * 0.054, 24, 96)
    stage.toggleAttribute('data-p', p)
    stage.style.setProperty('--u', `${u}px`)
    stage.style.setProperty('--pad', `${pad}px`)
    eng.size(w, h)
    const { year } = base
    const wall = base.wall(p)
    const n = pieceCount(year, wall)
    const shade: Shade = { cast: new Float32Array(n), line: new Uint8Array(n) }
    const scene: Scene = {
      ...base,
      wall,
      eng,
      shade,
      w,
      h,
      p,
      u,
      pad,
      ww,
      touch: matchMedia('(pointer: coarse)').matches,
      still: reduceMotion() || eng.plain,
      time: this.clock,
      dt: 0,
      opening: this.sc?.opening ?? null,
      warm: this.warm,
      want: this.want,
      clocks: this.clocks,
      replay: null,
      tower: false,
      picks: [],
      here: () => this.stops[this.at] ?? null,
      hud: (...a) => this.hud(...a),
      wake: () => this.wake(),
      letGo: () => {
        if (scene.replay) scene.replay.held = false
        this.wake()
      },
      next: () => this.next(),
      leave: () => this.leave(),
      again: () => this.playAgain(),
      announce: (text) => {
        this.parts.live.textContent = text
      },
      figure: (name, text) => {
        const el = this.figures.get(name)
        if (el && el.textContent !== text) el.textContent = text
      },
    }
    for (let i = 0; i < n; i++) {
      if (!isExtra(scene, i)) shade.line[i] = 1
    }
    shade.line[ix.extra(scene, EXTRA.ninja)] = 1
    for (let s = 0; s < year.series.length; s++) shade.cast[ix.small(scene, s)] = 0.07
    for (let s = 0; s < MOST_LEADERS; s++) shade.cast[ix.large(scene, s)] = 0.055
    return { scene, stops: stopsOf(scene) }
  }

  private readonly figures = new Map<string, HTMLElement>()

  /** Measures the words of the pages and lays the pictures out around them. */
  adopt(scene: Scene, defs: StopDef[]): void {
    const { over, under, stage } = this.parts
    const { pal, tone } = this.base
    const size = pieceCount(scene.year, scene.wall)
    this.sc = scene
    this.figures.clear()
    for (const n of over.querySelectorAll<HTMLElement>('[data-figure]')) this.figures.set(n.dataset.figure ?? '', n)
    const box = stage.getBoundingClientRect()
    const rect = (n: Element) => {
      const r = n.getBoundingClientRect()
      return { x: r.left - box.left + r.width / 2, y: r.top - box.top + r.height / 2, w: r.width, h: r.height }
    }
    const accent = this.groundFor(null)
    const tinted = tone ? this.groundFor(tone) : accent

    this.stops = defs.map((def, k): Stop => {
      const el = over.children[k] as HTMLElement
      const back = under.children[k] as HTMLElement
      this.fit(el)
      const at: Slots['at'] = {}
      for (const host of [el, back]) {
        for (const n of host.querySelectorAll<HTMLElement>('[data-slot]')) at[n.dataset.slot ?? ''] = rect(n)
      }
      const lines = [...el.querySelectorAll('.rw-in:not(.rw-scrim, .rw-axis)')].map((n) => {
        const r = rect(n)
        return r.y + r.h / 2
      })
      const stop: Stop = Object.assign(Object.create(def) as StopDef, {
        k,
        cam: camOf(def.cam),
        bg: def.ground === 'brand' ? pal.brand : def.lead === undefined ? accent : tinted,
        tone: def.ground === 'brand' ? ('brand' as const) : ('dark' as const),
        picture: new Shot(0),
        q: { text: Math.max(0, ...lines), at },
        el,
        back,
        words: [],
        visible: null,
        active: null,
        rest: null,
        restLay: null,
        version: 0,
        id: def.id,
      })
      if (def.shot) stop.picture = def.shot()
      else {
        stop.picture = new Shot(size)
        def.put?.(penFor(scene, stop.picture), stop.q)
      }
      const pins = el.querySelector<HTMLElement>('.rw-pins')
      pins?.replaceChildren(...(def.pins?.(stop.q) ?? []).map((pin) => this.pin(pin)))
      for (const n of pins?.children ?? []) {
        // A label at the edge moves in rather than being cut.
        const r = rect(n)
        const off = Math.max(8 - (r.x - r.w / 2), 0) - Math.max(r.x + r.w / 2 - scene.w + 8, 0)
        if (off) (n as HTMLElement).style.marginLeft = `${off}px`
      }
      return stop
    })
    const all = chaptersOf(scene)
    this.legs = this.stops.slice(1).map((s, i) => {
      const way = typeof s.way === 'function' ? s.way(s.q, s) : (s.way ?? {})
      const before = this.stops[i]
      return new Leg({ shot: before.picture, cam: before.cam }, { shot: s.picture, cam: s.cam }, way, size, all)
    })
    for (const s of this.stops) s.words = this.wordsOf(s)
    this.out = new Float32Array(size * F)
    this.lay = new Int16Array(size)
    this.passing = this.passingBy()
    this.hud(0, '', '')
    this.seen = -1
    this.drawn = {}
    const cut = this.p !== this.to
    this.p = this.to = clamp(Math.round(this.to), 1, this.end)
    this.again = null
    this.drag = null
    if (cut) {
      this.arrive()
      this.render()
      this.settle()
    }
    this.wake()
  }

  /** The dark ground, tinted by a colour. It is worked out by the browser, so it is the tint the app itself has. */
  private groundFor(tone: Rgb | null): Rgb {
    const { stage } = this.parts
    const was = stage.style.getPropertyValue('--ground-tint')
    stage.style.setProperty('--ground-tint', css(tone ?? this.base.pal.brand))
    const probe = document.createElement('canvas')
    probe.width = probe.height = 1
    const g = probe.getContext('2d', { willReadFrequently: true })
    const i = document.createElement('i')
    i.style.color = 'var(--app-bg)'
    stage.append(i)
    let rgb: Rgb = this.base.pal.bg
    if (g) {
      g.fillStyle = getComputedStyle(i).color
      g.fillRect(0, 0, 1, 1)
      const [r, gr, b] = g.getImageData(0, 0, 1, 1).data
      rgb = [r, gr, b]
    }
    i.remove()
    stage.style.setProperty('--ground-tint', was)
    return rgb
  }

  /** Words that would run out of their column, in a language with longer ones or on a narrow screen, get smaller. */
  private fit(el: HTMLElement): void {
    for (const n of el.querySelectorAll<HTMLElement>('[data-fit]')) {
      const column = n.closest<HTMLElement>('.rw-w') ?? el
      n.style.removeProperty('--fit')
      const style = getComputedStyle(column)
      const room = column.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight)
      const wide = Math.max(n.scrollWidth, n.offsetWidth)
      let k = room > 0 && wide > room ? Math.max(0.3, room / wide) : 1
      if (k < 1) n.style.setProperty('--fit', k.toFixed(3))
      for (let i = 0; i < 6 && column.scrollHeight > column.clientHeight + 2 && k > 0.4; i++) {
        k *= 0.9
        n.style.setProperty('--fit', k.toFixed(3))
      }
    }
  }

  private pin(pin: Pin): HTMLElement {
    const n = document.createElement('div')
    n.className = `rw-pin rw-in ${pin.cls ?? ''}`
    n.style.left = `${pin.x}px`
    n.style.top = `${pin.y}px`
    if (pin.at !== undefined) n.dataset.at = String(pin.at)
    if (pin.nap) n.append(this.parts.nap.cloneNode(true))
    if (pin.title) {
      const b = document.createElement('b')
      b.textContent = pin.title
      n.append(b)
    }
    if (pin.text) n.append(pin.text)
    if (pin.while) this.whiles.set(n, pin.while)
    return n
  }
  private readonly whiles = new WeakMap<HTMLElement, () => boolean>()

  private wordsOf(s: Stop): Word[] {
    const [first, long, step = 0.035] = this.legs[s.k - 1]?.way.text ?? [0.66, 0.24]
    let line = 0
    return [...s.back.querySelectorAll<HTMLElement>('.rw-in'), ...s.el.querySelectorAll<HTMLElement>('.rw-in')].map((n): Word => {
      const { at, len } = n.dataset
      const own = n.classList
      return {
        n,
        at: at ? Number(at) : Math.min(first + line++ * step, 1 - long),
        len: len ? Number(len) : at ? Math.min(long, 1 - Number(at)) : long,
        out: 0,
        count: n.dataset.n ? Number(n.dataset.n) : null,
        even: 'even' in n.dataset,
        flat: own.contains('rw-fade'),
        stay: own.contains('rw-stay'),
        key: '',
      }
    })
  }

  /** Running back to the start, single pages in the accent colour would flash by. Only the longest row of them stays. */
  private passing = new Set<Stop>()
  private passingBy(): Set<Stop> {
    const rows: Stop[][] = []
    for (const s of this.stops) {
      if (s.tone !== 'brand') continue
      const row = rows[rows.length - 1]
      if (row && row[row.length - 1].k === s.k - 1) row.push(s)
      else rows.push([s])
    }
    const longest = rows.reduce<Stop[]>((a, b) => (b.length > a.length ? b : a), [])
    return new Set(rows.filter((r) => r !== longest).flat())
  }
  private look(s: Stop): { bg: Rgb; tone: Stop['tone'] } {
    return this.again && this.passing.has(s) ? { bg: this.base.pal.bg, tone: 'dark' } : s
  }

  // --- one picture for one place on the line ---

  private get at(): number {
    return Math.round(this.p)
  }
  private get end(): number {
    return this.stops.length - 1
  }
  private get seam(): number {
    return (this.warm.get('seam') ?? this.base.year.seam) / 24
  }

  /** What the buttons changed on a page is also where the flights to and from it begin. */
  private carry(leg: Leg, side: 'from' | 'into', s: Stop): void {
    if (!s.rest || !s.restLay || leg[side] === s.version) return
    leg[side] = s.version
    if (side === 'into') {
      leg.b0 ??= leg.b.slice()
      leg.lb0 ??= leg.lb.slice()
    }
    const a = side === 'into' ? leg.b : leg.a
    const lay = side === 'into' ? leg.lb : leg.la
    for (let i = 0; i < lay.length; i++) {
      if (!s.picture.on[i] || (side === 'into' && leg.way.rawB?.(i))) continue
      const o = i * F
      a.set(s.rest.subarray(o, o + F), o)
      lay[i] = s.restLay[i]
      if (side === 'from' && leg.way.before) leg.edit(a, i, leg.way.before(i, a, o))
    }
  }

  private render(): Stop {
    const { eng, out, lay, stops, legs, end } = this
    const sc = this.sc as Scene
    const { opening } = sc
    this.p = clamp(this.p, 0, end)
    const k = Math.min(Math.floor(this.p + 1e-7), end)
    let part = this.p - k
    if (part < 1e-5) part = 0
    // At rest this is the end of the way there.
    const j = part ? k : Math.max(0, k - 1)
    const u = part || k === 0 ? part : 1
    const leg = legs[j]
    const A = stops[j]
    const B = stops[j + 1]
    for (const i of new Set([this.seen - 1, this.seen])) {
      if (i >= 0 && i !== j && legs[i]) legs[i].way.dom?.(i < j ? 1 : 0)
    }
    this.seen = j
    if (u < 1) {
      this.carry(leg, 'from', A)
      this.carry(leg, 'into', B)
    } else if (leg.into && leg.b0 && leg.lb0) {
      leg.b.set(leg.b0)
      leg.lb.set(leg.lb0)
      leg.into = 0
    }
    leg.at(u, out, lay)
    const eased = (leg.way.camEase ?? INOUT)(u)
    const cam = leg.way.cam ? camOf(leg.way.cam(u, leg.camA, leg.camB, eased)) : camMix(leg.camA, leg.camB, eased)
    leg.way.fn?.(u, out, lay, leg)
    leg.way.dom?.(u)
    if (u === 1 && B.pose) {
      B.pose(out, lay)
      B.rest ??= new Float32Array(out.length)
      B.restLay ??= new Int16Array(lay.length)
      B.rest.set(out)
      B.restLay.set(lay)
      B.version++
    }
    if (u > 0) B.last?.(out, lay)
    if (u < 1) A.last?.(out, lay)
    if (!sc.still) {
      const a = 1 - smooth(0, 0.3, u)
      const b = smooth(0.62, 1, u)
      if (a > 0.001) A.live?.(out, sc.time, a, cam)
      if (b > 0.001) B.live?.(out, sc.time, b, cam)
    }
    const tilt = mix(A.tilt ?? 0, B.tilt ?? 0, u)
    const depth = mix(A.depth ?? 1, B.depth ?? 1, u)
    const [mx, my] = this.eased
    cam.ry += mx * tilt
    cam.rx -= my * tilt
    eng.parallax = [-mx * 90 * depth, -my * 60 * depth]
    eng.shift = [0, 0]
    if (opening) {
      const { near, shift } = this.window()
      Object.assign(cam, zoom(eng.f, near, cam, opening.view))
      eng.shift = [shift[0] * (1 - opening.view), shift[1] * (1 - opening.view)]
    }
    this.drawGround(A, B, leg, u)
    this.drawWords(A, B, leg, opening ? Math.min(u, opening.said) : u)
    eng.draw(out, lay, cam, sc.shade)
    const { at } = this
    if (this.drawn.at !== at) {
      this.drawn.at = at
      this.on.page(at)
    }
    return u > 0.5 ? B : A
  }

  /** The next colour arrives as a wipe with a cause, never as a flash. */
  private drawGround(A: Stop, B: Stop, leg: Leg, u: number): void {
    const [g0, g1] = this.parts.grounds
    const { stage } = this.parts
    const a = this.look(A)
    const b = this.look(B)
    const way: Wipe = this.again ? 'fade' : (leg.way.wipe ?? 'fade')
    const [w0, w1] = this.again ? [0, 1] : (leg.way.wipeAt ?? [0.12, 0.62])
    const g = clamp((u - w0) / (w1 - w0), 0, 1)
    const same = a.bg.every((v, i) => Math.abs(v - b.bg[i]) < 0.6)
    const c0 = css(way === 'fade' && !same ? mixRgb(a.bg, b.bg, smooth(0, 1, g)) : a.bg)
    const c1 = css(b.bg)
    if (this.drawn.c0 !== c0) g0.style.background = this.drawn.c0 = c0
    if (this.drawn.c1 !== c1) g1.style.background = this.drawn.c1 = c1
    let clip: string
    if (way === 'fade' || same || g <= 0) clip = HIDDEN
    else if (g >= 1) clip = 'none'
    else if (way === 'dawn') clip = `inset(0 0 0 ${mix(100, this.seam * 100, INOUT(g)).toFixed(2)}%)`
    else clip = WIPES[way](INOUT(g))
    if (this.drawn.clip !== clip) g1.style.clipPath = this.drawn.clip = clip
    this.eng.ground = mixRgb(a.bg, b.bg, smooth(0.3, 0.7, g))
    this.drawMarks(a, b, way, same ? 1 : g)
    const tone = g > 0.5 ? B : A
    if (this.drawn.tone !== tone) {
      this.drawn.tone = tone
      stage.dataset.tone = this.look(tone).tone
      stage.dataset.page = tone.id
      stage.style.setProperty('--ground-tint', css((tone.lead === undefined ? null : this.base.tone) ?? this.base.pal.brand))
    }
  }

  /** Each mark at the top takes the colour that suits what is behind it at this moment, also while the ground is changing. */
  private drawMarks(a: { tone: string }, b: { tone: string }, way: Wipe, g: number): void {
    const { marks } = this.parts
    const sc = this.sc as Scene
    const [x0, x1] = covered(way, g, this.seam)
    const list = marks.children
    const o = ix.extra(sc, EXTRA.night) * F
    const edge = this.out[o + O] > 0.5 ? (this.out[o + X] + this.out[o + W] / 2) / sc.w : 0
    let key = ''
    let dark = 0
    for (let i = 0; i < list.length; i++) {
      const x = (i + 0.5) / list.length
      const onDark = x < edge || (x >= x0 && x <= x1 ? b : a).tone !== 'brand'
      key += +onDark
      dark += +onDark
    }
    if (this.drawn.marks === key) return
    this.drawn.marks = key
    for (let i = 0; i < list.length; i++) list[i].toggleAttribute('data-brand', key[i] === '0')
    marks.style.setProperty('--shade', dark === list.length ? '1' : '0')
  }

  /** The words follow the same line as the picture. */
  private drawWords(A: Stop, B: Stop, leg: Leg, u: number): void {
    const gone0 = leg.way.gone ?? 0.16
    const gone = mix(gone0, Math.max(gone0, 0.3), this.back)
    for (const s of this.stops) {
      const inn = s === B
      const visible = inn ? u > 0.001 : s === A && u < 1
      if (s.visible !== visible) {
        s.visible = visible
        for (const n of [s.el, s.back]) n.style.visibility = visible ? 'visible' : 'hidden'
      }
      const active = visible && (inn ? u > 0.98 : u < 0.02) && !this.left
      if (s.active !== active) {
        s.active = active
        s.el.inert = !active
        s.back.inert = !active
      }
      if (!visible) continue
      for (const it of s.words) {
        let v: number
        if (it.stay) v = +(inn ? u > 0.02 : u <= 0.02)
        else if (inn) v = OUT((u - it.at) / it.len)
        else v = 1 - smooth(0, it.flat ? gone * 2 : gone, u)
        const show = this.whiles.get(it.n)
        if (show && !show()) v = 0
        let count = ''
        if (it.count !== null) {
          const run = !inn ? 1 : it.even ? counted(u) : OUT((u - it.at) / Math.min(it.len * 1.8, 1 - it.at))
          count = formatNumber(Math.round(it.count * run))
        }
        const key = `${v.toFixed(3)}${inn}${count}`
        if (it.key === key) continue
        it.key = key
        it.n.style.opacity = v.toFixed(3)
        if (!it.flat) it.n.style.translate = v === 1 ? 'none' : `0 ${(inn ? (1 - v) * 26 : -(1 - v) * 14).toFixed(1)}px`
        if (count && it.n.textContent !== count) it.n.textContent = count
      }
    }
  }

  /** The line of text that travels along: small at the bottom, or large where the page's own figure will stand. */
  private hud(o: number, title: string, text: string, mode: HudMode = '', x?: number, say = 1): void {
    const { hud } = this.parts
    const [b, span] = [hud.children[0] as HTMLElement, hud.children[1] as HTMLElement]
    const shown = Number(hud.style.opacity) > 0
    const opacity = o.toFixed(3)
    if (hud.style.opacity !== opacity) hud.style.opacity = opacity
    if (!(o > 0)) return
    if (!shown || hud.dataset.mode !== mode) hud.dataset.mode = mode
    hud.style.left = x ? `${x * 100}%` : ''
    hud.style.setProperty('--say', say.toFixed(3))
    if (b.textContent !== title) b.textContent = title
    if (span.textContent !== text) span.textContent = text
  }

  private tip(tip?: readonly [number, number, string, string?] | null): void {
    const n = this.parts.tip
    if (!tip) {
      n.hidden = true
      return
    }
    const [x, y, title, text] = tip
    n.hidden = false
    n.children[0].textContent = title
    n.children[1].textContent = text ?? ''
    const { w } = this.sc as Scene
    n.style.left = `${clamp(x, n.offsetWidth / 2 + 8, w - n.offsetWidth / 2 - 8)}px`
    n.style.top = `${Math.max(y, 34 + n.offsetHeight)}px`
  }

  // --- moving along the line ---

  /** A second tap, a change of direction or letting go never changes the speed from one frame to the next. */
  private travel(dt: number): void {
    const { legs, to } = this
    const sc = this.sc as Scene
    if (sc.still) {
      this.p = to
      return
    }
    const d = Math.sign(to - this.p)
    const legAt = (s: number) => clamp(s > 0 ? Math.floor(this.p + 1e-6) : Math.ceil(this.p - 1e-6) - 1, 0, legs.length - 1)
    const { ms } = legs[legAt(d)]
    const far = Math.abs(to - this.p)
    let want: number
    if (this.again) want = Math.max(1, ms / 230) * (0.45 + 0.55 * smooth(0, 1.2, Math.min(far, this.again.from - this.p)))
    else if (far > 1.001) want = this.rate * Math.max(2.2, (ms / 1500) * 3)
    else want = this.rate * (d < 0 ? Math.max(1.5, ms / 1100) : 1)
    want *= d / motionPace()
    this.speed = this.speed ? this.speed + (want - this.speed) * (1 - Math.exp(-dt / 110)) : want
    // Through a page without a stop: what is left of the frame goes into the next way, at the speed it had.
    for (let left = dt, n = 0; left > 0.01 && n < 6; n++) {
      const s = Math.sign(this.speed) || d
      const i = legAt(s)
      const edge = s > 0 ? i + 1 : i
      const v = this.speed / legs[i].ms
      const need = v ? (edge - this.p) / v : 1e9
      if (need > left) {
        this.p += v * left
        break
      }
      this.p = edge
      left -= need
      if (s !== d) {
        this.speed = 0
        break
      }
      if ((to - this.p) * d <= 1e-6) break
      this.speed *= legs[legAt(s)].ms / legs[i].ms
    }
    if ((to - this.p) * d <= 1e-6) this.p = to
  }

  private readonly frame = (now: number) => {
    this.raf = 0
    const { sc, eased, pointer, warm, want } = this
    if (!sc || !this.stops.length) return
    const { still } = sc
    const real = now - this.last || 16
    const dt = Math.min(50, real)
    this.last = now
    sc.time = this.clock += dt / 1000
    sc.dt = dt / 1000
    this.watchPace(real)
    const { drag } = this
    if (drag && !still) {
      const before = this.p
      this.p += (drag.at - this.p) * (1 - Math.exp(-dt / 50))
      if (Math.abs(drag.at - this.p) < 2e-4) this.p = drag.at
      const leg = this.legs[clamp(Math.floor(Math.min(this.p, before) + 1e-6), 0, this.legs.length - 1)]
      this.speed = clamp(mix(this.speed, ((this.p - before) * leg.ms) / dt, 0.4), -8, 8)
    }
    let arrived = false
    if (this.p !== this.to && !drag) {
      this.travel(dt)
      arrived = this.p === this.to
      if (arrived) this.arrive()
    }
    for (const j of [0, 1] as const) eased[j] += (pointer[j] - eased[j]) * (1 - Math.exp(-dt / 230))
    let more = this.p !== this.to || Math.abs(pointer[0] - eased[0]) + Math.abs(pointer[1] - eased[1]) > 0.002
    for (const [key, goal] of want) {
      const v = warm.get(key) ?? 0
      const d = goal - v
      if (Math.abs(d) <= 0.002 || still) {
        warm.set(key, goal)
        continue
      }
      // The card and the covers on the dates page turn at a steady pace and are eased where they are drawn.
      const long = key === 'flip' ? 620 : key.startsWith('d') ? 430 : 0
      warm.set(key, v + (long ? clamp(d, -dt / long, dt / long) : d * (1 - Math.exp(-dt / 95))))
      more = true
    }
    for (const c of this.clocks.values()) {
      if (c.v >= 1) continue
      c.v = still ? 1 : Math.min(1, c.v + dt / c.ms)
      more = true
    }
    if (sc.replay) more = this.replay(dt) || more
    const resting = this.stops[this.at]
    if (Math.abs(this.p - this.at) > 0.002) resting.reset?.()
    this.parts.stage.toggleAttribute('data-back', this.again !== null && this.p > 1.35)
    this.back = this.p === this.to ? 0 : this.back + ((this.speed < 0 ? 1 : 0) - this.back) * (1 - Math.exp(-dt / 60))
    const cur = this.render()
    if (arrived) this.settle()
    if (more || (cur.live && !still && !document.hidden)) this.wake()
  }

  /** The race, dragged by its timeline or running on from where it was let go. */
  private replay(dt: number): boolean {
    const sc = this.sc as Scene
    const { replay } = sc
    if (!replay) return false
    if (this.stops[this.at].id !== 'race' || this.p !== this.to) {
      sc.replay = null
      return false
    }
    if (replay.held) return false
    replay.ms = sc.still ? Infinity : replay.ms + dt * replay.fast
    if (replay.ms > this.base.race.total + TAIL) sc.replay = null
    return true
  }

  /** A machine that cannot draw this many pixels in time gets fewer of them. */
  private watchPace(real: number): void {
    if (real > 400) return
    this.slow = real > 30 ? this.slow + 1 : Math.max(0, this.slow - 2)
    if (this.slow < 24 || this.eng.quality <= 0.45) return
    this.slow = 0
    this.eng.quality *= 0.78
    this.eng.size(this.eng.w, this.eng.h)
  }

  wake(): void {
    if (!this.raf && !this.shut) this.raf = requestAnimationFrame(this.frame)
  }

  private arrive(): void {
    this.rate = 1
    this.speed = 0
    this.again = null
    this.parts.stage.removeAttribute('data-mute')
  }

  /** Arrived and drawn: a screen reader hears what the page says, and words can only be read out once they show. */
  private settle(): void {
    const s = this.stops[this.at]
    this.on.settled(s)
    const words = [...s.el.querySelectorAll<HTMLElement>('.rw-w, .rw-fig:not(.rw-w *)')].map((n) => n.innerText)
    this.parts.live.textContent = s.says?.() ?? words.join(' ').replace(/\s+/g, ' ').trim()
  }

  /** On its way out, or gone. */
  get leaving(): boolean {
    return this.left || this.shut
  }

  private get busy(): boolean {
    return this.again !== null || this.growing !== null || this.left || this.shut || !this.stops.length
  }

  next(): void {
    this.tip()
    if (this.busy) return
    const { sc } = this
    if (sc?.replay && !sc.replay.held) {
      sc.replay.fast = 9
      return this.wake()
    }
    if (this.p < this.to) {
      const { ms } = this.legs[Math.floor(this.p)]
      if (ms > 3000 && this.to - this.p < 1) {
        // A tap during a long one runs it to its end.
        this.rate = 7
      } else {
        this.rate = 1.6
        this.to = Math.min(this.to + 1, this.end)
      }
      return this.wake()
    }
    if (this.p >= this.end) return this.leave()
    this.to = Math.floor(this.p + 1e-6) + 1
    this.wake()
  }

  prev(): void {
    this.tip()
    if (this.busy) return
    this.to = Math.max(1, this.p > this.to ? this.to - 1 : Math.ceil(this.p - 1e-6) - 1)
    this.wake()
  }

  jump(k: number): void {
    this.tip()
    if (this.busy) return
    this.to = clamp(k, 1, this.end)
    const way = this.to - this.p
    if (Math.abs(way) > 3) {
      // Past this many pages the flight is only flicker: what is on screen melts into the last stretch of it.
      this.stops[this.at].reset?.()
      this.melt(true)
      this.p = this.to - Math.sign(way)
      this.speed = 0
    }
    this.wake()
  }

  /** What is on screen fades out over what comes next. `whole`: with its picture, not just its words. */
  private melt(whole: boolean): void {
    const { eng, sc } = this
    if (!sc || sc.still) return
    const { stage, grounds } = this.parts
    const ghost = document.createElement('div')
    ghost.className = 'rw-ghost'
    ghost.inert = true
    if (whole) this.render()
    const shown = this.stops.filter((s) => s.visible)
    if (whole) {
      const copy = document.createElement('canvas')
      copy.width = eng.canvas.width
      copy.height = eng.canvas.height
      copy.getContext('2d')?.drawImage(eng.canvas, 0, 0)
      ghost.append(...grounds.map((g) => g.cloneNode()), ...shown.map((s) => s.back.cloneNode(true)), copy)
    }
    ghost.append(...shown.map((s) => s.el.cloneNode(true)))
    stage.append(ghost)
    const fade = ghost.animate([{ opacity: 1 }, { opacity: 0 }], {
      duration: pacedMs(whole ? CINEMATIC.enter : DUR.slide),
      easing: EASE_LOOP_CSS,
      fill: 'forwards',
    })
    fade.onfinish = () => ghost.remove()
  }

  /** The year runs back to where it started. */
  private playAgain(): void {
    if (this.busy) return
    const { ui, year } = this.base
    for (const s of this.stops) s.reset?.()
    ui.set({ date: -1, guess: -1, seam: year.seam })
    for (const key of this.want.keys()) if (/^[dg]\d/.test(key)) this.want.set(key, 0)
    this.want.set('seam', year.seam)
    this.again = { from: this.p }
    this.to = 1
    this.wake()
  }

  // --- the way in and out ---

  /** Where the camera stands for the window on the page, and how far the picture has to be moved to go on where it was. */
  private window(): { near: Camera; shift: [number, number] } {
    const { w, h } = this.sc as Scene
    const view = this.shared
    const r = this.slot()
    if (view) {
      // A scroll bar that went away has made the stage a little wider.
      return { near: windowCamera(view.w, h, view.rect), shift: [r.left - view.rect.left + (view.w - w) / 2, r.top - view.rect.top] }
    }
    return { near: windowCamera(w, h, r), shift: [0, 0] }
  }

  /** The view of the page's own window, as long as the stage is still the size it was drawn for. */
  private get shared(): WallView | null {
    const { w, h } = this.sc as Scene
    const { view } = this.origin
    return view && view.h === h && Math.abs(view.w - w) < 24 ? view : null
  }

  private slotRect: DOMRect | null = null
  private slot(): DOMRect {
    const { w, h } = this.sc as Scene
    this.slotRect ??= this.origin.rect() ?? new DOMRect(w / 2 - 60, h / 2 - 30, 120, 60)
    return this.slotRect
  }

  /** The window: 0 the size of its slot, 1 the whole screen. */
  private cut(e: number): void {
    const { stage, veil } = this.parts
    veil.style.opacity = (0.7 * smooth(0, 0.6, e)).toFixed(3)
    // A window without a picture of its own appears and disappears in the button it came from.
    stage.style.opacity = this.origin.view ? '1' : smooth(0, 0.14, e).toFixed(3)
    if (e >= 1) {
      stage.style.clipPath = 'none'
      return
    }
    const r = this.slot()
    const { w, h } = this.sc as Scene
    const k = 1 - e
    const sides = [r.top, w - r.right, h - r.bottom, r.left].map((v) => `${(v * k).toFixed(1)}px`).join(' ')
    stage.style.clipPath = `inset(${sides} round ${(this.origin.radius * k).toFixed(1)}px)`
  }

  private show(q: Opening | null): void {
    const sc = this.sc as Scene
    sc.opening = q
    this.cut(q ? q.cut : 1)
    this.wake()
  }

  private grow(ms: number, each: (t: number) => void, end: () => void): void {
    if (this.growing) cancelAnimationFrame(this.growing.raf)
    if ((this.sc as Scene).still) {
      this.growing = null
      each(1)
      end()
      return
    }
    const long = ms * motionPace()
    const t0 = performance.now()
    const run = (now: number) => {
      const t = clamp((now - t0) / long, 0, 1)
      if (t < 1) this.growing = { raf: requestAnimationFrame(run) }
      else this.growing = null
      each(t)
      if (t >= 1) end()
    }
    this.growing = { raf: requestAnimationFrame(run) }
  }

  /** A copy of the words on the page's window, because the real ones lie behind the stage. */
  private front(back: boolean): void {
    const words = this.origin.front?.()
    if (!words || (this.sc as Scene).still) return
    const r = words.getBoundingClientRect()
    const copy = words.cloneNode(true) as HTMLElement
    copy.inert = true
    copy.classList.add('rw-front')
    for (const [side, v] of [['left', r.left], ['top', r.top], ['width', r.width], ['height', r.height]] as const) {
      copy.style.setProperty(side, `${v}px`)
    }
    this.parts.stage.after(copy)
    const fade = copy.animate([{ opacity: +!back }, { opacity: +back }], {
      duration: pacedMs(DUR.slide),
      easing: EASE_MOVE_CSS,
      fill: 'forwards',
    })
    if (!back) fade.onfinish = () => copy.remove()
  }

  /** The window grows over the page. `page`: the one to go on with; then the welcome keeps quiet. */
  open(page: string | null): void {
    const found = page ? this.stops.findIndex((s) => s.id === page) : -1
    const k = found > 1 && found < this.end ? found : 1
    const { stage } = this.parts
    if (k > 1) stage.setAttribute('data-mute', '')
    this.show(openingAt(0))
    this.front(false)
    this.grow(
      k > 1 ? 1500 : 2900,
      (t) => this.show(openingAt(t)),
      () => {
        this.show(null)
        stage.setAttribute('data-open', '')
        if (k > 1) return this.jump(k)
        this.render()
        this.settle()
      },
    )
  }

  /** The way out is the way in, backwards: the page that was open melts into the wall of covers, and the wall sinks into its slot. */
  leave(): void {
    if (this.shut || this.left || !this.sc || !this.stops.length) return
    this.left = true
    this.on.leaving(this.to > 1 ? this.stops[this.to].id : null)
    this.tip()
    const { sc, eng, end } = this
    const { stage } = this.parts
    const at = this.at
    const bye = this.p === end
    const opening = sc.opening
    const year = bye || at === 1
    const was: Opening = opening ?? (year ? { ...OPENED, turn: +bye } : { ...OPENED, view: 0.62, off: 0.9, on: 0, pop: 0 })
    if (!opening) this.melt(!year)
    stage.removeAttribute('data-open')
    stage.removeAttribute('data-mute')
    stage.removeAttribute('data-back')
    stage.setAttribute('data-leaving', '')
    for (const s of this.stops) s.reset?.()
    this.drag = null
    this.grip = null
    this.again = null
    this.speed = 0
    sc.replay = null
    this.p = this.to = 1
    this.slotRect = null
    const live: Opening = { ...was, said: 0 }
    let back = false
    this.show({ ...live })
    this.grow(
      1250,
      (t) => {
        live.view = was.view * (1 - LEAVE(clamp((t - 0.06) / 0.94, 0, 1)))
        live.cut = was.cut * (1 - LEAVE(clamp((t - 0.12) / 0.88, 0, 1)))
        live.off = was.off * (1 - smooth(0.05, 0.62, t))
        live.pop = was.pop * (1 - smooth(0, 0.2, t))
        if (t > 0.7 && !back) {
          back = true
          this.front(true)
        }
        this.show({ ...live })
      },
      () => {
        if (this.shut) return
        this.show(openingAt(0))
        this.render()
        // Straight after drawing: a moment later the browser has thrown the pixels away.
        const rect = this.slot()
        this.origin.done?.(eng.canvas, rect, { w: sc.w, h: sc.h, rect, ...this.shared, time: this.clock })
        this.dispose()
        this.on.closed()
      },
    )
  }

  // --- taps, keys, scrolling and swiping ---

  private listen(): void {
    const { stage } = this.parts
    const on = <K extends keyof HTMLElementEventMap>(
      target: HTMLElement | Window | Document,
      type: K | 'visibilitychange',
      fn: (e: HTMLElementEventMap[K]) => void,
      options?: AddEventListenerOptions,
    ) => {
      target.addEventListener(type, fn as EventListener, options)
      this.offs.push(() => target.removeEventListener(type, fn as EventListener, options))
    }
    on(stage, 'click', this.guard, { capture: true })
    on(stage, 'click', this.onClick)
    on(stage, 'pointerdown', this.onDown, { capture: true })
    on(stage, 'pointermove', this.onMove)
    on(stage, 'pointerup', this.onUp)
    on(stage, 'pointercancel', this.onUp)
    on(stage, 'pointerleave', () => {
      this.pointer = [0, 0]
      this.tip()
      if (this.p === this.to) this.stops[this.at]?.tip?.(-1e4, -1e4)
      this.wake()
    })
    on(stage, 'touchstart', this.onTouchStart, { passive: true })
    on(stage, 'touchmove', this.onTouchMove, { passive: true })
    on(stage, 'touchend', this.onTouchEnd)
    on(stage, 'touchcancel', this.onTouchEnd)
    on(stage, 'wheel', this.onWheel, { passive: false })
    on(window, 'keydown', this.onKey)
    on(document, 'visibilitychange', () => {
      this.last = performance.now()
      this.wake()
    })
  }

  private spot(e: MouseEvent): [number, number] {
    const r = this.parts.stage.getBoundingClientRect()
    return [e.clientX - r.left, e.clientY - r.top]
  }

  private skipClick(ms: number): void {
    this.moved = true
    setTimeout(() => {
      this.moved = false
    }, ms)
  }

  private readonly guard = (e: MouseEvent) => {
    if (!this.moved && !this.growing) return
    e.stopPropagation()
    e.preventDefault()
  }

  private readonly onClick = (e: MouseEvent) => {
    if (this.busy || (e.target instanceof Element && e.target.closest('button, input'))) return this.wake()
    const [x, y] = this.spot(e)
    if (this.p === this.to && this.stops[this.at].hit?.(x, y)) return this.wake()
    if (x < (this.sc as Scene).w * 0.22 && this.at > 1) this.prev()
    else this.next()
  }

  private grabAt(e: PointerEvent): Grip | null {
    if (this.busy || this.p !== this.to) return null
    const [x, y] = this.spot(e)
    return this.stops[this.at].grab?.(x, y, e.target instanceof Element ? e.target : null) ?? null
  }

  private readonly onDown = (e: PointerEvent) => {
    const it = this.grabAt(e)
    if (!it) return
    this.grip = { it, id: e.pointerId, at: this.spot(e), far: 0 }
    this.parts.stage.setPointerCapture(e.pointerId)
    this.wake()
  }

  private readonly onMove = (e: PointerEvent) => {
    const { stage } = this.parts
    const { sc, grip } = this
    if (!sc || this.busy) return
    const [x, y] = this.spot(e)
    if (grip) {
      if (e.pointerId !== grip.id) return
      grip.far = Math.max(grip.far, Math.hypot(x - grip.at[0], y - grip.at[1]))
      stage.dataset.grab = 'held'
      this.tip()
      if (grip.far > 3) grip.it.move(x, y)
      return
    }
    if (e.pointerType !== 'mouse') return
    if (!sc.still) this.pointer = [(x / sc.w) * 2 - 1, (y / sc.h) * 2 - 1]
    // The arrows show where the pointer is about to click.
    stage.dataset.side = x < sc.w * 0.22 && this.at > 1 ? 'left' : x > sc.w * 0.78 ? 'right' : ''
    if (this.p === this.to) {
      this.tip(this.stops[this.at].tip?.(x, y))
      if (this.grabAt(e)) stage.dataset.grab = 'free'
      else delete stage.dataset.grab
    } else this.tip()
    this.wake()
  }

  private readonly onUp = (e: PointerEvent) => {
    const { grip } = this
    if (!grip || e.pointerId !== grip.id) return
    this.grip = null
    delete this.parts.stage.dataset.grab
    grip.it.drop?.(grip.far)
    this.skipClick(60)
    this.wake()
  }

  /** Dragging and scrolling move the line itself: let go and it finishes the way it was heading. */
  private pull(d: number): void {
    if (this.busy) return
    const { legs, end } = this
    this.drag ??= { p0: Math.round(this.p), at: this.p, d: 0, out: 0 }
    const { drag } = this
    const ahead = drag.at > drag.p0 || (drag.at === drag.p0 && d > 0)
    const leg = legs[clamp(ahead ? drag.p0 : drag.p0 - 1, 0, legs.length - 1)]
    drag.at = clamp(drag.at + d / Math.sqrt(leg.ms / 1500), Math.max(1, drag.p0 - 1), Math.min(end, drag.p0 + 1))
    drag.d = drag.at - drag.p0
    if (this.p >= end && d > 0) drag.out += d
    this.wake()
  }

  private free(): void {
    const { drag } = this
    if (!drag) return
    this.drag = null
    const { d, p0, out } = drag
    // Swiped on from the goodbye.
    if (out > 0.07 && d === 0) return this.leave()
    this.to = clamp(Math.abs(d) > 0.07 ? p0 + Math.sign(d) : p0, 1, this.end)
    this.rate = 1
    if (this.p === this.to) this.speed = 0
    this.wake()
  }

  private readonly onTouchStart = (e: TouchEvent) => {
    const input = e.target instanceof Element && e.target.closest('input')
    this.touch = this.grip || input ? null : { x: e.touches[0].clientX, y: e.touches[0].clientY, on: false, upright: false }
  }

  private readonly onTouchMove = (e: TouchEvent) => {
    const { touch, sc } = this
    if (!touch || !sc) return
    const x = e.touches[0].clientX
    const y = e.touches[0].clientY
    if (!touch.on) {
      if (Math.hypot(x - touch.x, y - touch.y) < 12) return
      touch.on = true
      touch.upright = Math.abs(y - touch.y) > Math.abs(x - touch.x)
      touch.x = x
      touch.y = y
      return
    }
    const d = touch.upright ? (touch.y - y) / (sc.h * 0.75) : (touch.x - x) / (sc.w * 0.95)
    touch.x = x
    touch.y = y
    this.pull(d)
  }

  private readonly onTouchEnd = () => {
    if (this.touch?.on) {
      this.free()
      this.skipClick(350)
    }
    this.touch = null
  }

  /** One gesture moves at most one page. */
  private readonly onWheel = (e: WheelEvent) => {
    e.preventDefault()
    const { wheel } = this
    const d = (Math.abs(e.deltaY) > Math.abs(e.deltaX) ? e.deltaY : e.deltaX) * (e.deltaMode ? 30 : 1)
    const fresh = e.timeStamp - wheel.last > 170
    wheel.last = e.timeStamp
    if (this.busy) return
    if (fresh) wheel.block = false
    if (wheel.block) return
    if (!this.drag && this.p !== this.to) {
      // While the line moves, a new gesture counts like a tap.
      wheel.block = true
      if (fresh && Math.abs(d) > 3) {
        if (d > 0) this.next()
        else this.prev()
      }
      return
    }
    if (this.p >= this.end && d > 0 && !this.drag) {
      wheel.block = true
      return
    }
    // A notch of a mouse wheel is a tap, a trackpad drags.
    if (Math.abs(d) >= 90 && fresh && !this.drag) {
      wheel.block = true
      this.jump(Math.round(this.p) + Math.sign(d))
      return
    }
    this.pull(clamp(d, -160, 160) / 620)
    clearTimeout(wheel.timer)
    if (this.drag && Math.abs(this.drag.d) >= 0.11) {
      wheel.block = true
      this.free()
      return
    }
    wheel.timer = window.setTimeout(() => this.free(), 130)
  }

  private readonly onKey = (e: KeyboardEvent) => {
    if (e.metaKey || e.ctrlKey || e.altKey || e.defaultPrevented) return
    const target = e.target instanceof Element ? e.target : null
    const { key } = e
    if (key === 'Escape') {
      e.preventDefault()
      return this.leave()
    }
    if (target?.matches('input')) return
    if (['ArrowRight', 'ArrowDown', 'PageDown'].includes(key) || (key === ' ' && !target?.closest('button'))) {
      e.preventDefault()
      this.next()
    } else if (['ArrowLeft', 'ArrowUp', 'PageUp'].includes(key)) {
      e.preventDefault()
      this.prev()
    }
  }

  /** The end of the line, for the marks at the top. */
  get pages(): number {
    return this.end
  }
}

