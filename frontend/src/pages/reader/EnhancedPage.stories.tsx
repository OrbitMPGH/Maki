import '../../styles/reader.css'
import { useEffect, useMemo, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { serverEnhancedUrl } from '../../api/reader'
import { applyA11yAttributes, setA11yPref } from '../../lib/a11yPrefs'
import EnhancedPage from './EnhancedPage'
import { EnhanceScope, type PageEnhance } from './enhanceRuntime'
import { FULL_REGION } from './pageShape'
import type { ServerEnhance } from './useServerEnhance'

const SRC = '/mock/page/4401/1.svg'
const STANDBY: React.CSSProperties = { position: 'fixed', inset: 0, visibility: 'hidden', pointerEvents: 'none' }

/** Every set of pages the scope reported as wanted by Auto, in order. */
const reported: number[][] = []
/** What the host heard from `onShowing`, and when an upscale started fading in, in order. */
const events: string[] = []

const READY: ServerEnhance = {
  chapterId: 4401,
  model: 'maki-2x',
  pageVersion: 'v1',
  states: new Map([[0, 'ready']]),
  shown: new Set(),
  reportShown: () => {},
  reportMissing: () => {},
}

interface HarnessProps {
  /** Start in standby, shown by the "Show page" button. */
  standby?: boolean
  /** A second page of the same size, in a box that shows it stretched. */
  stretchedSibling?: boolean
  server?: ServerEnhance | null
  /** The server's upscale turns ready when the "Upscale ready" button is pressed. */
  readyLater?: boolean
}

function Harness({ standby: startInStandby = true, stretchedSibling = false, server: given = null, readyLater = false }: HarnessProps) {
  const [ready, setReady] = useState(false)
  const later = useMemo<ServerEnhance>(() => ({ ...READY, states: new Map(ready ? [[0, 'ready']] : []) }), [ready])
  const server = readyLater ? later : given
  const [image, setImage] = useState<HTMLImageElement | null>(null)
  const [box, setBox] = useState<HTMLDivElement | null>(null)
  const [siblingBox, setSiblingBox] = useState<HTMLDivElement | null>(null)
  const [standby, setStandby] = useState(startInStandby)
  const [covered, setCovered] = useState(false)
  const [enhance] = useState<PageEnhance>(() => ({
    mode: 'auto',
    preset: null,
    engine: null,
    scope: new EnhanceScope(undefined, (pages) => reported.push([...pages])),
    layout: 'contain',
  }))

  useEffect(() => {
    const element = new Image()
    element.src = SRC
    void element.decode().then(() => setImage(element))
  }, [])

  return (
    <>
      <button type="button" onClick={() => setStandby(false)}>
        Show page
      </button>
      {readyLater && (
        <button type="button" onClick={() => setReady(true)}>
          Upscale ready
        </button>
      )}
      <div ref={setBox} style={standby ? STANDBY : { position: 'relative', width: 400, height: 600 }}>
        {/* The host's own image, hidden once the upscale covers it, as in RegionPage. */}
        {image && (
          <img
            src={SRC}
            alt=""
            className="story-host-page"
            style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', visibility: covered ? 'hidden' : undefined }}
          />
        )}
        {image && (
          <EnhancedPage
            image={image}
            src={SRC}
            region={FULL_REGION}
            rotate={0}
            alt="Page 1"
            enhance={enhance}
            page={0}
            server={server}
            priority={0}
            box={box}
            standby={standby}
            onShowing={(showing) => {
              events.push(`showing:${showing}`)
              setCovered(showing)
            }}
          />
        )}
      </div>
      {stretchedSibling && (
        <div ref={setSiblingBox} style={{ position: 'relative', width: 1000 / devicePixelRatio, height: 1500 / devicePixelRatio }}>
          {image && (
            <EnhancedPage
              image={image}
              src={SRC}
              region={FULL_REGION}
              rotate={0}
              alt="Page 2"
              enhance={enhance}
              page={1}
              priority={1}
              box={siblingBox}
              onShowing={() => {}}
            />
          )}
        </div>
      )}
    </>
  )
}

const meta = {
  title: 'pages/reader/EnhancedPage',
  component: Harness,
  beforeEach: () => {
    reported.length = 0
    events.length = 0
  },
} satisfies Meta<typeof Harness>

export default meta
type Story = StoryObj<typeof meta>

/**
 * An 800x1200 page waiting for a turn sits in a box that fills the viewport. Measured there it would
 * count as stretched on Auto and be sent to the server, then dropped once the real 400x600 box is measured.
 */
export const StandbyIsNotMeasured: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('canvas.reader-enhanced')).not.toBeNull())
    await new Promise((resolve) => setTimeout(resolve, 500))
    await expect(reported).toHaveLength(0)

    await userEvent.click(await canvas.findByRole('button', { name: 'Show page' }))
    await waitFor(() => expect(reported.length).toBeGreaterThan(0))
    await new Promise((resolve) => setTimeout(resolve, 500))
    await expect(reported.flat()).not.toContain(0)
  },
}

/**
 * Border crop trims each page by its own amount, so pages of one release shown near the threshold
 * fall on both sides of it. A page of the same size as one shown stretched is wanted too.
 */
export const SameSizeFollowsAStretchedPage: Story = {
  args: { standby: false, stretchedSibling: true },
  play: async () => {
    await waitFor(() => expect(reported.at(-1)).toEqual(expect.arrayContaining([0, 1])))
  },
}

/** A page Auto measured as plain still shows the server's upscale once it is ready: it costs nothing more. */
export const ReadyUpscaleShowsOnAPlainPage: Story = {
  args: { standby: false, server: READY },
  play: async ({ canvasElement }) => {
    const server = await waitFor(() => {
      const element = canvasElement.querySelector<HTMLImageElement>('img.reader-enhanced-server')
      expect(element?.dataset.enhanced).toBe('true')
      return element!
    })
    await expect(server.getAttribute('src')).toContain('/reader/chapter/4401/page/0/enhanced')
    await expect(reported.flat()).not.toContain(0)
  },
}

/**
 * The test runner asks for reduced motion, which turns the fade off. These stories answer the
 * media query with "no preference" so the fade can run, and put it back afterwards.
 */
function allowMotion() {
  const original = window.matchMedia
  window.matchMedia = (query: string) => {
    const list = original.call(window, query)
    if (!query.includes('prefers-reduced-motion')) return list
    return new Proxy(list, {
      get: (target, key) => {
        if (key === 'matches') return false
        const value = Reflect.get(target, key, target) as unknown
        return typeof value === 'function' ? (value as (...args: unknown[]) => unknown).bind(target) : value
      },
    })
  }
  applyA11yAttributes()
  return () => {
    window.matchMedia = original
    applyA11yAttributes()
  }
}

/**
 * Records `fade` in `events` whenever an upscale starts fading in, and `fade:<animation>` with the
 * animation reader.css runs for it. The runner zeroes animation durations, so the fallback timer
 * would end a fade with no CSS behind it; the name shows the CSS is there.
 */
function watchFades(root: HTMLElement) {
  const observer = new MutationObserver((records) => {
    for (const record of records) {
      const target = record.target as HTMLElement
      if (target.dataset.fade === undefined) continue
      events.push('fade', `fade:${getComputedStyle(target).animationName}`)
    }
  })
  observer.observe(root, { subtree: true, attributes: true, attributeFilter: ['data-fade'] })
  return observer
}

/** The plain page has been on screen longer than EnhancedPage's PLAIN_MS (250 ms). */
async function plainPainted() {
  await new Promise((resolve) => setTimeout(resolve, 400))
}

const serverImage = (root: HTMLElement) => root.querySelector<HTMLImageElement>('img.reader-enhanced-server')

/**
 * An upscale that lands on a page already on screen fades in, and the host keeps its own image up
 * (no `showing:true`) until the fade has ended, so nothing blank shows between them.
 */
export const UpscaleFadesInOnAPageOnScreen: Story = {
  args: { standby: false, readyLater: true },
  beforeEach: allowMotion,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('canvas.reader-enhanced')).not.toBeNull())
    const observer = watchFades(canvasElement)
    await plainPainted()
    await userEvent.click(await canvas.findByRole('button', { name: 'Upscale ready' }))
    await waitFor(() => expect(serverImage(canvasElement)?.dataset.enhanced).toBe('true'))
    await waitFor(() => expect(events).toContain('showing:true'))
    observer.disconnect()
    await expect(events).toContain('fade')
    await expect(events).toContain('fade:reader-enhanced-in')
    await expect(events.indexOf('fade')).toBeLessThan(events.indexOf('showing:true'))
    await waitFor(() => expect(serverImage(canvasElement)?.dataset.fade).toBeUndefined())
  },
}

/** A turn onto a page whose upscale is already decoded swaps it in with no fade. */
export const ReadyUpscaleOnATurnDoesNotFade: Story = {
  args: { standby: true, server: READY },
  beforeEach: async () => {
    const restore = allowMotion()
    // Warmed like useWarmServerPages does ahead of a turn.
    const warm = new Image()
    warm.src = await serverEnhancedUrl(READY.chapterId, 0, READY.model, READY.pageVersion)
    await warm.decode()
    return restore
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('canvas.reader-enhanced')).not.toBeNull())
    const observer = watchFades(canvasElement)
    await userEvent.click(await canvas.findByRole('button', { name: 'Show page' }))
    await waitFor(() => expect(serverImage(canvasElement)?.dataset.enhanced).toBe('true'))
    await new Promise((resolve) => setTimeout(resolve, 300))
    observer.disconnect()
    await expect(events).not.toContain('fade')
    await expect(events).toContain('showing:true')
  },
}

/**
 * A turn onto a page whose upscale the server already made, but which still has to load (preload
 * off, or a jump past the preload window), swaps it in at once when it arrives.
 */
export const ReadyUpscaleStillLoadingOnATurnDoesNotFade: Story = {
  // Its own page version, so the browser has no copy of the image from another story.
  args: { standby: true, server: { ...READY, pageVersion: 'slow' } },
  beforeEach: allowMotion,
  parameters: {
    msw: [
      http.get(api('/reader/chapter/:id/page/:n/enhanced'), async () => {
        await delay(700)
        return new HttpResponse(
          '<svg xmlns="http://www.w3.org/2000/svg" width="400" height="600"><rect width="400" height="600" fill="#ddd"/></svg>',
          { headers: { 'Content-Type': 'image/svg+xml' } },
        )
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('canvas.reader-enhanced')).not.toBeNull())
    const observer = watchFades(canvasElement)
    await userEvent.click(await canvas.findByRole('button', { name: 'Show page' }))
    await waitFor(() => expect(serverImage(canvasElement)?.dataset.enhanced).toBe('true'), { timeout: 3000 })
    await new Promise((resolve) => setTimeout(resolve, 100))
    observer.disconnect()
    await expect(events).not.toContain('fade')
    await expect(events).toContain('showing:true')
  },
}

/** Under reduced motion an upscale landing on a page on screen swaps in at once. */
export const NoFadeUnderReducedMotion: Story = {
  args: { standby: false, readyLater: true },
  beforeEach: () => {
    const restore = allowMotion()
    setA11yPref('reduceMotion', 'always')
    return () => {
      setA11yPref('reduceMotion', 'system')
      restore()
    }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('canvas.reader-enhanced')).not.toBeNull())
    const observer = watchFades(canvasElement)
    await plainPainted()
    await userEvent.click(await canvas.findByRole('button', { name: 'Upscale ready' }))
    await waitFor(() => expect(serverImage(canvasElement)?.dataset.enhanced).toBe('true'))
    await waitFor(() => expect(events).toContain('showing:true'))
    await new Promise((resolve) => setTimeout(resolve, 100))
    observer.disconnect()
    await expect(events).not.toContain('fade')
  },
}
