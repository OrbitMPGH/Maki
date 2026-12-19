import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getJson } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import { noRole, route, type Scope } from '../../../.storybook/storyHelpers'
import type { ReaderManifest } from '../../api/reader'
import ReaderPage from './ReaderPage'

const meta = {
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/read/:chapterId', ['/read/1132']) },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>
type Pt = { x: number; y: number }

const withPrefs = (prefs: Partial<ReaderManifest['prefs']>) =>
  getJson('/reader/chapter/:id', { ...chapters[1132], prefs: { ...chapters[1132].prefs, ...prefs } })
const pause = (ms: number) => new Promise((r) => setTimeout(r, ms))
const pName = (n: number) => `Chapter 132 - page ${n}`
const seeP = (c: Scope, n: number) => waitFor(() => expect(c.getByRole('img', { name: pName(n) })).toBeVisible())
const noP = (c: Scope, n: number) => noRole(c, 'img', pName(n))
const spread = (c: Pt, d: number): [Pt, Pt] => [{ x: c.x - d, y: c.y }, { x: c.x + d, y: c.y }]

const fire = (el: HTMLElement, type: string, id: number, p: Pt, pointerType = 'touch') =>
  el.dispatchEvent(new PointerEvent(type, {
    bubbles: true, cancelable: true, composed: true, pointerId: id, pointerType,
    isPrimary: id === 1, button: 0, buttons: type === 'pointerup' ? 0 : 1, clientX: p.x, clientY: p.y,
  }))

function drag(s: HTMLElement, a: Pt, b: Pt, pointerType = 'touch') {
  fire(s, 'pointerdown', 1, a, pointerType)
  for (let i = 1; i <= 6; i++) fire(s, 'pointermove', 1, { x: a.x + ((b.x - a.x) * i) / 6, y: a.y + ((b.y - a.y) * i) / 6 }, pointerType)
  fire(s, 'pointerup', 1, b, pointerType)
  s.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: b.x, clientY: b.y }))
}

function pinch(s: HTMLElement, c: Pt, from: number, to: number) {
  const [a, b] = spread(c, from)
  fire(s, 'pointerdown', 1, a); fire(s, 'pointerdown', 2, b)
  for (let i = 1; i <= 8; i++) {
    const [p, q] = spread(c, from + ((to - from) * i) / 8)
    fire(s, 'pointermove', 1, p); fire(s, 'pointermove', 2, q)
  }
  const [p, q] = spread(c, to)
  fire(s, 'pointerup', 2, q); fire(s, 'pointerup', 1, p)
}

const wheel = (s: HTMLElement, deltaY: number) => s.dispatchEvent(new WheelEvent('wheel', { bubbles: true, cancelable: true, deltaY, deltaMode: 0 }))

async function readySurface(c: Scope, el: HTMLElement, page = 6) {
  await c.findByRole('img', { name: pName(page) })
  const surface = el.querySelector<HTMLElement>('.reader-surface')
  if (!surface) throw new Error('The reader surface did not render')
  await waitFor(() => expect(surface).toHaveAttribute('data-gestures', 'paged'))
  const box = surface.getBoundingClientRect()
  return { surface, centre: { x: box.left + box.width / 2, y: box.top + box.height / 2 }, box }
}

export const SwipeTurnsThePage: Story = {
  play: async ({ canvas: c, canvasElement: el }) => {
    const { surface: s, centre: m } = await readySurface(c, el)
    drag(s, { x: m.x - 80, y: m.y }, { x: m.x + 80, y: m.y + 12 })
    await seeP(c, 7)
    await expect(el.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'false')

    drag(s, { x: m.x, y: m.y - 120 }, { x: m.x + 70, y: m.y + 120 })
    await pause(300)
    await noP(c, 8)
    await expect(el.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'false')

    drag(s, { x: m.x + 80, y: m.y }, { x: m.x - 80, y: m.y })
    await seeP(c, 6)
  },
}

export const SwipeFollowThroughAndSnapBack: Story = {
  play: async ({ canvas: c, canvasElement: el }) => {
    const { surface: s, centre: m } = await readySurface(c, el)
    const content = el.querySelector<HTMLElement>('.reader-paged')!
    const realMatchMedia = window.matchMedia.bind(window)
    window.matchMedia = (q: string) => {
      const list = realMatchMedia(q)
      return q === '(prefers-reduced-motion: reduce)' ? ({ ...list, matches: false, addEventListener: () => {}, removeEventListener: () => {} } as MediaQueryList) : list
    }
    try {
      fire(s, 'pointerdown', 1, m)
      fire(s, 'pointermove', 1, { x: m.x + 12, y: m.y })
      fire(s, 'pointermove', 1, { x: m.x + 22, y: m.y })
      await expect(s).toHaveAttribute('data-swiping', 'true')
      await expect(content.style.translate).not.toBe('')
      fire(s, 'pointerup', 1, { x: m.x + 22, y: m.y })
      await waitFor(() => expect(content.style.translate).toBe(''))
      await waitFor(() => expect(s).not.toHaveAttribute('data-swiping'))
      await expect(c.getByRole('img', { name: pName(6) })).toBeVisible()
    } finally {
      window.matchMedia = realMatchMedia
    }
  },
}

export const WheelTurnsOncePerGesture: Story = {
  play: async ({ canvas: c, canvasElement: el }) => {
    const { surface: s } = await readySurface(c, el)
    for (let i = 0; i < 50; i++) { wheel(s, Math.max(1, Math.round(30 * Math.pow(0.92, i)))); await pause(12) }
    await seeP(c, 7); await pause(300); await noP(c, 8)
    wheel(s, 100); await seeP(c, 8); await pause(300)
    for (let i = 0; i < 30; i++) { wheel(s, -4); await pause(10) }
    await seeP(c, 7); await pause(300); await noP(c, 6)
  },
}

export const PinchZoomsAndPans: Story = {
  play: async ({ canvas: c, canvasElement: el }) => {
    const { surface: s, centre: m } = await readySurface(c, el)
    const content = el.querySelector<HTMLElement>('.reader-paged')!
    pinch(s, m, 40, 100)
    await waitFor(() => expect(content.style.transform).toBe('scale(2.5)'))
    await waitFor(() => expect(s).toHaveAttribute('data-zoomed', 'true'))
    await seeP(c, 6)

    const left = s.scrollLeft
    drag(s, { x: m.x + 60, y: m.y }, { x: m.x - 60, y: m.y })
    await waitFor(() => expect(s.scrollLeft).toBeGreaterThan(left + 60))
    await pause(300)
    await seeP(c, 6)

    for (let tap = 0; tap < 2; tap++) {
      fire(s, 'pointerdown', 1, m); fire(s, 'pointerup', 1, m)
      s.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: m.x, clientY: m.y }))
    }
    await waitFor(() => expect(content.style.transform).toBe(''))
    await waitFor(() => expect(s).not.toHaveAttribute('data-zoomed'))
  },
}

function touches(el: HTMLElement, type: string, pts: Pt[]) {
  const list = pts.map((p, i) => new Touch({ identifier: i + 1, target: el, clientX: p.x, clientY: p.y }))
  el.dispatchEvent(new TouchEvent(type, { bubbles: true, cancelable: true, composed: true, touches: type === 'touchend' ? [] : list, targetTouches: type === 'touchend' ? [] : list, changedTouches: list }))
}

function stripPinch(s: HTMLElement, c: Pt, from: number, to: number) {
  touches(s, 'touchstart', spread(c, from))
  for (let i = 1; i <= 8; i++) touches(s, 'touchmove', spread(c, from + ((to - from) * i) / 8))
  const during = { left: s.scrollLeft, top: s.scrollTop }
  touches(s, 'touchend', spread(c, to))
  return during
}

export const PinchZoomsTheStrip: Story = {
  parameters: route('/read/:chapterId', ['/read/3040']),
  play: async ({ canvas: c, canvasElement: el }) => {
    await c.findByRole('img', { name: 'Chapter 40 - page 1' })
    const s = el.querySelector<HTMLElement>('.reader-surface')!
    const strip = el.querySelector<HTMLElement>('.reader-continuous')!
    await waitFor(() => expect(s).toHaveAttribute('data-pinch', 'true'))
    await expect(s).toHaveAttribute('data-scroll', 'vertical')
    const b = s.getBoundingClientRect()
    const m = { x: b.left + b.width / 2, y: b.top + b.height / 2 }

    await expect(stripPinch(s, m, 40, 80)).toEqual({ left: s.scrollLeft, top: s.scrollTop })
    await waitFor(() => expect(strip.style.transform).toBe('scale(2)'))
    await waitFor(() => expect(s).toHaveAttribute('data-zoomed', 'true'))
    await expect(s).not.toHaveAttribute('data-scroll')
    await waitFor(() => expect(s.scrollWidth).toBeGreaterThan(s.clientWidth * 1.5))
    await waitFor(() => expect(s.scrollLeft).toBeGreaterThan(0))

    stripPinch(s, m, 80, 41)
    await waitFor(() => expect(strip.style.transform).toBe(''))
    await waitFor(() => expect(s).toHaveAttribute('data-scroll', 'vertical'))
    await expect(s.scrollLeft).toBe(0)

    stripPinch(s, m, 40, 60)
    await waitFor(() => expect(strip.style.transform).toBe('scale(1.5)'))
    ;(await c.findByRole('button', { name: 'Reset zoom', hidden: true })).click()
    await waitFor(() => expect(strip.style.transform).toBe(''))
    await waitFor(() => expect(s).not.toHaveAttribute('data-zoomed'))
  },
}

export const KindleTapZones: Story = {
  parameters: { msw: [withPrefs({ direction: 'ltr', tapLayout: 'kindle', tapWidth: 25 })] },
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    const { surface: s, box } = await readySurface(c, el)
    const tap = (x: number, y: number) => u.pointer({ keys: '[MouseLeft]', target: s, coords: { clientX: box.left + box.width * x, clientY: box.top + box.height * y } })
    await tap(0.6, 0.6); await seeP(c, 7)
    await tap(0.1, 0.6); await seeP(c, 6)
    drag(s, { x: box.left + box.width * 0.4, y: box.top + box.height * 0.6 }, { x: box.left + box.width * 0.7, y: box.top + box.height * 0.6 }, 'mouse')
    await pause(300); await noP(c, 7)
    await tap(0.5, 0.1)
    await waitFor(() => expect(el.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'true'))
  },
}

export const FitWidthScrollsFirst: Story = {
  parameters: { msw: [withPrefs({ fit: 'width' })] },
  play: async ({ canvas: c, canvasElement: el }) => {
    const { surface: s, centre: m } = await readySurface(c, el)
    await waitFor(() => expect(s.scrollHeight).toBeGreaterThan(s.clientHeight * 1.5))
    drag(s, { x: m.x, y: m.y + 100 }, { x: m.x, y: m.y - 100 })
    await waitFor(() => expect(s.scrollTop).toBeGreaterThan(150))

    s.scrollTop = 0; wheel(s, 100)
    s.scrollTop = s.scrollHeight; wheel(s, 100)
    await pause(300); await noP(c, 7)
    wheel(s, 100); await seeP(c, 7)
    await waitFor(() => expect(s.scrollTop).toBe(0))
  },
}
