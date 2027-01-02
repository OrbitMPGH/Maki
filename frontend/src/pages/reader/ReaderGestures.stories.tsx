import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderManifest } from '../../api/reader'
import ReaderPage from './ReaderPage'

const meta = {
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { path: '/read/:chapterId', initialEntries: ['/read/1132'] },
  },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = Parameters<NonNullable<Story['play']>>[0]['canvas']

const withManifest = (manifest: ReaderManifest) => http.get(api('/reader/chapter/:id'), () => HttpResponse.json(manifest))

const pause = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

interface Point {
  x: number
  y: number
}

function fire(target: HTMLElement, type: string, id: number, point: Point, pointerType = 'touch') {
  target.dispatchEvent(
    new PointerEvent(type, {
      bubbles: true,
      cancelable: true,
      composed: true,
      pointerId: id,
      pointerType,
      isPrimary: id === 1,
      button: 0,
      buttons: type === 'pointerup' ? 0 : 1,
      clientX: point.x,
      clientY: point.y,
    }),
  )
}

const lerp = (a: Point, b: Point, f: number) => ({ x: a.x + (b.x - a.x) * f, y: a.y + (b.y - a.y) * f })

/** One finger from `from` to `to`, then the click a browser may send after it. */
function drag(surface: HTMLElement, from: Point, to: Point, pointerType = 'touch') {
  fire(surface, 'pointerdown', 1, from, pointerType)
  for (let step = 1; step <= 6; step++) fire(surface, 'pointermove', 1, lerp(from, to, step / 6), pointerType)
  fire(surface, 'pointerup', 1, to, pointerType)
  surface.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: to.x, clientY: to.y }))
}

function pinch(surface: HTMLElement, centre: Point, from: number, to: number) {
  const at = (spread: number) => [
    { x: centre.x - spread, y: centre.y },
    { x: centre.x + spread, y: centre.y },
  ]
  const [a, b] = at(from)
  fire(surface, 'pointerdown', 1, a)
  fire(surface, 'pointerdown', 2, b)
  for (let step = 1; step <= 8; step++) {
    const [c, d] = at(from + ((to - from) * step) / 8)
    fire(surface, 'pointermove', 1, c)
    fire(surface, 'pointermove', 2, d)
  }
  const [c, d] = at(to)
  fire(surface, 'pointerup', 2, d)
  fire(surface, 'pointerup', 1, c)
}

function wheel(surface: HTMLElement, deltaY: number) {
  surface.dispatchEvent(new WheelEvent('wheel', { bubbles: true, cancelable: true, deltaY, deltaMode: 0 }))
}

async function readySurface(canvas: Canvas, canvasElement: HTMLElement, page: number) {
  await canvas.findByRole('img', { name: `Chapter 132 - page ${page}` })
  const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')
  if (!surface) throw new Error('The reader surface did not render')
  await waitFor(() => expect(surface).toHaveAttribute('data-gestures', 'paged'))
  const box = surface.getBoundingClientRect()
  return { surface, centre: { x: box.left + box.width / 2, y: box.top + box.height / 2 }, box }
}

/** Right to left: a swipe to the right moves on, to the left goes back. A steep drag does neither, and no swipe also taps. */
export const SwipeTurnsThePage: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    drag(surface, { x: centre.x - 80, y: centre.y }, { x: centre.x + 80, y: centre.y + 12 })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible())
    await expect(canvasElement.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'false')

    drag(surface, { x: centre.x, y: centre.y - 120 }, { x: centre.x + 70, y: centre.y + 120 })
    await pause(300)
    await expect(canvas.queryByRole('img', { name: 'Chapter 132 - page 8' })).toBeNull()
    await expect(canvasElement.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'false')

    drag(surface, { x: centre.x + 80, y: centre.y }, { x: centre.x - 80, y: centre.y })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible())
  },
}

/** A horizontal swipe drags the stage live under the finger and snaps back if released short of threshold. */
export const SwipeFollowThroughAndSnapBack: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    const content = canvasElement.querySelector<HTMLElement>('.reader-paged')!
    const realMatchMedia = window.matchMedia.bind(window)
    window.matchMedia = (query: string) => {
      const list = realMatchMedia(query)
      if (query === '(prefers-reduced-motion: reduce)') {
        return { ...list, matches: false, addEventListener: () => {}, removeEventListener: () => {} } as MediaQueryList
      }
      return list
    }
    try {
      fire(surface, 'pointerdown', 1, centre)
      fire(surface, 'pointermove', 1, { x: centre.x + 12, y: centre.y })
      fire(surface, 'pointermove', 1, { x: centre.x + 22, y: centre.y })
      await expect(surface).toHaveAttribute('data-swiping', 'true')
      await expect(content.style.translate).not.toBe('')
      // Short of both distance and fling thresholds: releasing snaps back and stays on page 6.
      fire(surface, 'pointerup', 1, { x: centre.x + 22, y: centre.y })
      await waitFor(() => expect(content.style.translate).toBe(''))
      await waitFor(() => expect(surface).not.toHaveAttribute('data-swiping'))
      await expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible()
    } finally {
      window.matchMedia = realMatchMedia
    }
  },
}

/** Runs `play` with the movement a reader without Reduce motion gets. */
async function moving(play: () => Promise<void>) {
  const realMatchMedia = window.matchMedia.bind(window)
  window.matchMedia = (query: string) =>
    query === '(prefers-reduced-motion: reduce)'
      ? ({ ...realMatchMedia(query), matches: false, addEventListener: () => {}, removeEventListener: () => {} } as MediaQueryList)
      : realMatchMedia(query)
  try {
    await play()
  } finally {
    window.matchMedia = realMatchMedia
  }
}

/** A finger down in the middle that has moved `by` pixels sideways, and is still down. */
function pull(surface: HTMLElement, centre: Point, by: number) {
  fire(surface, 'pointerdown', 1, centre)
  for (let step = 1; step <= 10; step++) fire(surface, 'pointermove', 1, { x: centre.x + (by * step) / 10, y: centre.y })
}

const beside = (root: HTMLElement) => root.querySelector<HTMLElement>('.reader-leaf[data-beside]')
const pagesOf = (leaf: HTMLElement | null) => [...(leaf?.querySelectorAll('img') ?? [])].map((img) => img.alt.replace(/.* page /, ''))

/**
 * The next page stands beside this one and both follow the finger. Let go past the limit, the same
 * page goes on into place: nothing in it is loaded or drawn again.
 */
export const NextPageBesideTheFinger: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre, box } = await readySurface(canvas, canvasElement, 6)
    await moving(async () => {
      pull(surface, centre, 160)
      await waitFor(() => expect(pagesOf(beside(canvasElement))).toEqual(['7']))
      const next = beside(canvasElement)!
      const image = next.querySelector('img')!
      // It waited just outside the screen, whatever empty space the page has at its sides.
      await waitFor(() => expect(image.getBoundingClientRect().right).toBeCloseTo(box.left + 150 - 12, 0))
      await expect(next.getBoundingClientRect().width).toBeCloseTo(surface.clientWidth, 0)
      await waitFor(() => expect(image).toHaveProperty('complete', true))
      fire(surface, 'pointerup', 1, { x: centre.x + 160, y: centre.y })
      // Still page 6 for the reader until the pages are there.
      await expect(canvas.getByText('Page 6 of 18')).toBeInTheDocument()
      await waitFor(() => expect(canvas.getByText('Page 7 of 18')).toBeInTheDocument())
      await expect(beside(canvasElement)).toBeNull()
      await expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBe(image)
      await expect(canvasElement.querySelector<HTMLElement>('.reader-paged')!.style.translate).toBe('')
    })
  },
}

/** Caught again on their way, the pages go on from where they are, and back if the finger takes them there. */
export const CaughtWhileItSettles: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    const paged = canvasElement.querySelector<HTMLElement>('.reader-paged')!
    await moving(async () => {
      pull(surface, centre, 160)
      fire(surface, 'pointerup', 1, { x: centre.x + 160, y: centre.y })
      await pause(40)
      const six = canvasElement.querySelector('.reader-leaf:not([data-beside]) img')!
      const before = six.getBoundingClientRect().left
      fire(surface, 'pointerdown', 1, centre)
      // Page 7 is the page now, and page 6 stands where it was.
      await expect(canvas.getByText('Page 7 of 18')).toBeInTheDocument()
      await expect(pagesOf(beside(canvasElement))).toEqual(['6'])
      await expect(Math.abs(six.getBoundingClientRect().left - before)).toBeLessThan(60)
      for (let step = 1; step <= 10; step++) fire(surface, 'pointermove', 1, { x: centre.x - 16 * step, y: centre.y })
      fire(surface, 'pointerup', 1, { x: centre.x - 160, y: centre.y })
      await waitFor(() => expect(canvas.getByText('Page 6 of 18')).toBeInTheDocument())
      await waitFor(() => expect(paged.style.translate).toBe(''))
      await expect(canvasElement.querySelector('.reader-leaf img')).toBe(six)
    })
  },
}

/** A short fast flick turns the page. */
export const FlickTurnsThePage: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    drag(surface, centre, { x: centre.x + 40, y: centre.y })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible())
  },
}

/** Zoomed in, a finger first moves the page to its own edge. Only a new drag from there takes the next one. */
export const ZoomedPageTurnsFromItsEdge: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    pinch(surface, centre, 40, 80)
    await waitFor(() => expect(surface).toHaveAttribute('data-zoomed', 'true'))
    for (let i = 0; i < 6 && surface.scrollLeft > 0; i++) {
      drag(surface, { x: centre.x - 150, y: centre.y }, { x: centre.x + 150, y: centre.y })
      await expect(beside(canvasElement)).toBeNull()
      await pause(100)
    }
    await expect(surface.scrollLeft).toBe(0)
    await expect(canvas.getByText('Page 6 of 18')).toBeInTheDocument()
    drag(surface, { x: centre.x - 80, y: centre.y }, { x: centre.x + 80, y: centre.y })
    await waitFor(() => expect(canvas.getByText('Page 7 of 18')).toBeInTheDocument())
    // It comes in with the edge that was next to this one.
    await waitFor(() => expect(surface.scrollLeft).toBeGreaterThan(surface.clientWidth * 0.8))
  },
}

/** The last page of a chapter has none beside it: it only gives a little. */
export const EndOfTheChapterGivesALittle: Story = {
  parameters: { msw: [withManifest({ ...chapters[1132], resumePage: 17 })] },
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 18)
    const paged = canvasElement.querySelector<HTMLElement>('.reader-paged')!
    await moving(async () => {
      pull(surface, centre, 40)
      await expect(beside(canvasElement)).toBeNull()
      await expect(parseFloat(paged.style.translate)).toBeGreaterThan(5)
      await expect(parseFloat(paged.style.translate)).toBeLessThan(30)
      await pause(150)
      fire(surface, 'pointermove', 1, { x: centre.x + 41, y: centre.y })
      await pause(150)
      fire(surface, 'pointerup', 1, { x: centre.x + 41, y: centre.y })
      await waitFor(() => expect(paged.style.translate).toBe(''))
      await expect(canvas.getByText('Page 18 of 18')).toBeInTheDocument()
    })
  },
}

/** Two pages at a time: the pair beside the pair. */
export const PairBesidePair: Story = {
  parameters: {
    msw: [withManifest({ ...chapters[1132], prefs: { ...chapters[1132].prefs, mode: 'double' } })],
  },
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    pull(surface, centre, 160)
    await waitFor(() => expect(pagesOf(beside(canvasElement))).toEqual(['9', '8']))
    fire(surface, 'pointerup', 1, { x: centre.x + 160, y: centre.y })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 8' })).toBeVisible())
    await expect(canvas.getByRole('img', { name: 'Chapter 132 - page 9' })).toBeVisible()
  },
}

/** A wide page shown in halves: its other half is what stands beside it. */
export const OtherHalfBesideTheFirst: Story = {
  parameters: {
    router: { path: '/read/:chapterId', initialEntries: ['/read/7703'] },
    msw: [
      withManifest({ ...chapters[1132], chapterId: 7703, prefs: { ...chapters[1132].prefs, splitWide: 'split' } }),
      http.get(api('/reader/chapter/7703/page/:n'), ({ params }) =>
        HttpResponse.redirect(`/mock/spread/7703/${Number(params.n) + 1}.svg`),
      ),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' }).style.left).toBe('-100%'))
    pull(surface, centre, 160)
    await waitFor(() => expect(beside(canvasElement)?.querySelector<HTMLElement>('.reader-region-image')?.style.left).toBe('0%'))
    fire(surface, 'pointerup', 1, { x: centre.x + 160, y: centre.y })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' }).style.left).toBe('0%'))
    await expect(canvas.getByText('Page 6 of 18')).toBeInTheDocument()
  },
}

/**
 * A trackpad flick is a long burst of shrinking deltas and turns one page, however long its inertia
 * runs. A wheel notch after a pause turns the next, and wheeling up goes back.
 */
export const WheelTurnsOncePerGesture: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface } = await readySurface(canvas, canvasElement, 6)
    for (let i = 0; i < 50; i++) {
      wheel(surface, Math.max(1, Math.round(30 * Math.pow(0.92, i))))
      await pause(12)
    }
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible())
    await pause(300)
    await expect(canvas.queryByRole('img', { name: 'Chapter 132 - page 8' })).toBeNull()

    wheel(surface, 100)
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 8' })).toBeVisible())
    await pause(300)
    for (let i = 0; i < 30; i++) {
      wheel(surface, -4)
      await pause(10)
    }
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible())
    await pause(300)
    await expect(canvas.queryByRole('img', { name: 'Chapter 132 - page 6' })).toBeNull()
  },
}

/**
 * Two fingers zoom the reader itself, not the browser. Zoomed, one finger pans and never turns the
 * page, and a double tap goes back to fit.
 */
export const PinchZoomsAndPans: Story = {
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    const content = canvasElement.querySelector<HTMLElement>('.reader-paged')!
    pinch(surface, centre, 40, 100)
    await waitFor(() => expect(content.style.transform).toBe('scale(2.5)'))
    await waitFor(() => expect(surface).toHaveAttribute('data-zoomed', 'true'))
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible())

    const left = surface.scrollLeft
    drag(surface, { x: centre.x + 60, y: centre.y }, { x: centre.x - 60, y: centre.y })
    await waitFor(() => expect(surface.scrollLeft).toBeGreaterThan(left + 60))
    await pause(300)
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible())

    for (let tap = 0; tap < 2; tap++) {
      fire(surface, 'pointerdown', 1, centre)
      fire(surface, 'pointerup', 1, centre)
      surface.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: centre.x, clientY: centre.y }))
    }
    await waitFor(() => expect(content.style.transform).toBe(''))
    await waitFor(() => expect(surface).not.toHaveAttribute('data-zoomed'))
  },
}

function touches(target: HTMLElement, type: string, points: Point[]) {
  const list = points.map((point, index) => new Touch({ identifier: index + 1, target, clientX: point.x, clientY: point.y }))
  target.dispatchEvent(
    new TouchEvent(type, {
      bubbles: true,
      cancelable: true,
      composed: true,
      touches: type === 'touchend' ? [] : list,
      targetTouches: type === 'touchend' ? [] : list,
      changedTouches: list,
    }),
  )
}

/** Returns where the surface was scrolled just before the fingers lifted. */
function stripPinch(surface: HTMLElement, centre: Point, from: number, to: number) {
  const at = (spread: number) => [
    { x: centre.x - spread, y: centre.y },
    { x: centre.x + spread, y: centre.y },
  ]
  touches(surface, 'touchstart', at(from))
  for (let step = 1; step <= 8; step++) touches(surface, 'touchmove', at(from + ((to - from) * step) / 8))
  const during = { left: surface.scrollLeft, top: surface.scrollTop }
  touches(surface, 'touchend', at(to))
  return during
}

/**
 * Continuous: two fingers zoom the strip around their midpoint, which then scrolls both ways. The
 * scroll only moves once the fingers lift (Safari eases back from a scroll written mid-gesture).
 * The toolbar's reset and a pinch back to fit both return it to one axis.
 */
export const PinchZoomsTheStrip: Story = {
  parameters: {
    router: { path: '/read/:chapterId', initialEntries: ['/read/3040'] },
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const strip = canvasElement.querySelector<HTMLElement>('.reader-continuous')!
    await waitFor(() => expect(surface).toHaveAttribute('data-pinch', 'true'))
    await expect(surface).toHaveAttribute('data-scroll', 'vertical')
    const box = surface.getBoundingClientRect()
    const centre = { x: box.left + box.width / 2, y: box.top + box.height / 2 }

    const before = { left: surface.scrollLeft, top: surface.scrollTop }
    const during = stripPinch(surface, centre, 40, 80)
    await expect(during).toEqual(before)
    await waitFor(() => expect(strip.style.transform).toBe('scale(2)'))
    await waitFor(() => expect(surface).toHaveAttribute('data-zoomed', 'true'))
    await expect(surface).not.toHaveAttribute('data-scroll')
    await waitFor(() => expect(surface.scrollWidth).toBeGreaterThan(surface.clientWidth * 1.5))
    await waitFor(() => expect(surface.scrollLeft).toBeGreaterThan(0))

    stripPinch(surface, centre, 80, 41)
    await waitFor(() => expect(strip.style.transform).toBe(''))
    await waitFor(() => expect(surface).toHaveAttribute('data-scroll', 'vertical'))
    await expect(surface.scrollLeft).toBe(0)

    stripPinch(surface, centre, 40, 60)
    await waitFor(() => expect(strip.style.transform).toBe('scale(1.5)'))
    const reset = await canvas.findByRole('button', { name: 'Reset zoom', hidden: true })
    reset.click()
    await waitFor(() => expect(strip.style.transform).toBe(''))
    await waitFor(() => expect(surface).not.toHaveAttribute('data-zoomed'))
  },
}

/** Kindle, left to right: most of the page goes forward, a strip on the left goes back, the top opens the bars. */
export const KindleTapZones: Story = {
  parameters: {
    msw: [
      withManifest({
        ...chapters[1132],
        prefs: { ...chapters[1132].prefs, direction: 'ltr', tapLayout: 'kindle', tapWidth: 25 },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const { surface, box } = await readySurface(canvas, canvasElement, 6)
    const at = (x: number, y: number) => ({ clientX: box.left + box.width * x, clientY: box.top + box.height * y })
    await userEvent.pointer({ keys: '[MouseLeft]', target: surface, coords: at(0.6, 0.6) })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible())
    await userEvent.pointer({ keys: '[MouseLeft]', target: surface, coords: at(0.1, 0.6) })
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible())

    // A mouse drag that ends in a forward zone is not a click there: it turns back, as a finger would.
    drag(surface, { x: box.left + box.width * 0.4, y: box.top + box.height * 0.6 }, { x: box.left + box.width * 0.7, y: box.top + box.height * 0.6 }, 'mouse')
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 5' })).toBeVisible())
    await pause(300)
    await expect(canvas.queryByRole('img', { name: 'Chapter 132 - page 6' })).toBeNull()

    await userEvent.pointer({ keys: '[MouseLeft]', target: surface, coords: at(0.5, 0.1) })
    await waitFor(() => expect(canvasElement.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'true'))
  },
}

/**
 * Fit width on a page taller than the screen: a finger drag scrolls it, and the wheel scrolls before
 * it turns. A gesture that scrolled to the bottom stops there; the next one turns the page.
 */
export const FitWidthScrollsFirst: Story = {
  parameters: {
    msw: [withManifest({ ...chapters[1132], prefs: { ...chapters[1132].prefs, fit: 'width' } })],
  },
  play: async ({ canvas, canvasElement }) => {
    const { surface, centre } = await readySurface(canvas, canvasElement, 6)
    await waitFor(() => expect(surface.scrollHeight).toBeGreaterThan(surface.clientHeight * 1.5))
    drag(surface, { x: centre.x, y: centre.y + 100 }, { x: centre.x, y: centre.y - 100 })
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(150))

    // The drag's glide can reach the bottom on a slow runner, and a first wheel there would turn.
    surface.scrollTop = 0
    wheel(surface, 100)
    surface.scrollTop = surface.scrollHeight
    wheel(surface, 100)
    await pause(300)
    await expect(canvas.queryByRole('img', { name: 'Chapter 132 - page 7' })).toBeNull()

    wheel(surface, 100)
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible())
    await waitFor(() => expect(surface.scrollTop).toBe(0))
  },
}
