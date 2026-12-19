import '../../styles/reader.css'
import { useEffect, useMemo, useState, type CSSProperties } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { clickBtn } from '../../../.storybook/storyHelpers'
import { serverEnhancedUrl } from '../../api/reader'
import { applyA11yAttributes, setA11yPref } from '../../lib/a11yPrefs'
import EnhancedPage from './EnhancedPage'
import { EnhanceScope, type PageEnhance } from './enhanceRuntime'
import { FULL_REGION } from './pageShape'
import type { ServerEnhance } from './useServerEnhance'

const SRC = '/mock/page/4401/1.svg'
const STANDBY: CSSProperties = { position: 'fixed', inset: 0, visibility: 'hidden', pointerEvents: 'none' }
const reported: number[][] = []
const events: string[] = []
const wait = (ms: number) => new Promise((r) => setTimeout(r, ms))
const serverImage = (root: HTMLElement) => root.querySelector<HTMLImageElement>('img.reader-enhanced-server')

const READY: ServerEnhance = {
  chapterId: 4401, model: 'maki-2x', pageVersion: 'v1', states: new Map([[0, 'ready']]),
  shown: new Set(), reportShown: () => {}, reportMissing: () => {},
}

function Harness({ standby: init = true, stretchedSibling = false, server: given = null, readyLater = false }: {
  standby?: boolean; stretchedSibling?: boolean; server?: ServerEnhance | null; readyLater?: boolean
}) {
  const [ready, setReady] = useState(false)
  const later = useMemo<ServerEnhance>(() => ({ ...READY, states: new Map(ready ? [[0, 'ready']] : []) }), [ready])
  const [image, setImage] = useState<HTMLImageElement | null>(null)
  const [box, setBox] = useState<HTMLDivElement | null>(null)
  const [siblingBox, setSiblingBox] = useState<HTMLDivElement | null>(null)
  const [standby, setStandby] = useState(init)
  const [covered, setCovered] = useState(false)
  const [enhance] = useState<PageEnhance>(() => ({
    mode: 'auto', preset: null, engine: null,
    scope: new EnhanceScope(undefined, (pages) => reported.push([...pages])), layout: 'contain',
  }))

  useEffect(() => { const el = new Image(); el.src = SRC; void el.decode().then(() => setImage(el)) }, [])
  const shared = { image: image!, src: SRC, region: FULL_REGION, rotate: 0 as const, enhance }

  return (
    <>
      <button type="button" onClick={() => setStandby(false)}>Show page</button>
      {readyLater && <button type="button" onClick={() => setReady(true)}>Upscale ready</button>}
      <div ref={setBox} style={standby ? STANDBY : { position: 'relative', width: 400, height: 600 }}>
        {image && (
          <>
            <img src={SRC} alt="" className="story-host-page" style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', visibility: covered ? 'hidden' : undefined }} />
            <EnhancedPage {...shared} alt="Page 1" page={0} server={readyLater ? later : given} priority={0} box={box} standby={standby} onShowing={(s) => { events.push(`showing:${s}`); setCovered(s) }} />
          </>
        )}
      </div>
      {stretchedSibling && (
        <div ref={setSiblingBox} style={{ position: 'relative', width: 1000 / devicePixelRatio, height: 1500 / devicePixelRatio }}>
          {image && <EnhancedPage {...shared} alt="Page 2" page={1} priority={1} box={siblingBox} onShowing={() => {}} />}
        </div>
      )}
    </>
  )
}

const meta = {
  title: 'pages/reader/EnhancedPage',
  component: Harness,
  beforeEach: () => { reported.length = 0; events.length = 0 },
} satisfies Meta<typeof Harness>

export default meta
type Story = StoryObj<typeof meta>

function allowMotion() {
  const orig = window.matchMedia
  window.matchMedia = (q: string) => {
    const list = orig.call(window, q)
    if (!q.includes('prefers-reduced-motion')) return list
    return new Proxy(list, {
      get: (t, k) => {
        if (k === 'matches') return false
        const v = Reflect.get(t, k, t) as unknown
        return typeof v === 'function' ? (v as (...a: unknown[]) => unknown).bind(t) : v
      },
    })
  }
  applyA11yAttributes()
  return () => { window.matchMedia = orig; applyA11yAttributes() }
}

function watchFades(root: HTMLElement) {
  const observer = new MutationObserver((rs) => {
    for (const r of rs) {
      const t = r.target as HTMLElement
      if (t.dataset.fade !== undefined) events.push('fade', `fade:${getComputedStyle(t).animationName}`)
    }
  })
  observer.observe(root, { subtree: true, attributes: true, attributeFilter: ['data-fade'] })
  return observer
}

const waitCanvas = (el: HTMLElement) => waitFor(() => expect(el.querySelector('canvas.reader-enhanced')).not.toBeNull())
const waitServer = (el: HTMLElement, timeout?: number) =>
  waitFor(() => { const img = serverImage(el); expect(img?.dataset.enhanced).toBe('true'); return img! }, timeout ? { timeout } : undefined)

async function runFadeCheck(el: HTMLElement, trigger: () => Promise<void>, opts: { preWait?: number; postWait?: number; timeout?: number; waitShowing?: boolean } = {}) {
  await waitCanvas(el)
  const observer = watchFades(el)
  if (opts.preWait) await wait(opts.preWait)
  await trigger()
  await waitServer(el, opts.timeout)
  if (opts.waitShowing) await waitFor(() => expect(events).toContain('showing:true'))
  if (opts.postWait) await wait(opts.postWait)
  observer.disconnect()
}

export const StandbyIsNotMeasured: Story = {
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await waitCanvas(el)
    await wait(500)
    await expect(reported).toHaveLength(0)
    await clickBtn(c, u, 'Show page')
    await waitFor(() => expect(reported.length).toBeGreaterThan(0))
    await wait(500)
    await expect(reported.flat()).not.toContain(0)
  },
}

export const SameSizeFollowsAStretchedPage: Story = {
  args: { standby: false, stretchedSibling: true },
  play: async () => { await waitFor(() => expect(reported.at(-1)).toEqual(expect.arrayContaining([0, 1]))) },
}

export const ReadyUpscaleShowsOnAPlainPage: Story = {
  args: { standby: false, server: READY },
  play: async ({ canvasElement: el }) => {
    await expect((await waitServer(el)).getAttribute('src')).toContain('/reader/chapter/4401/page/0/enhanced')
    await expect(reported.flat()).not.toContain(0)
  },
}

export const UpscaleFadesInOnAPageOnScreen: Story = {
  args: { standby: false, readyLater: true },
  beforeEach: allowMotion,
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await runFadeCheck(el, async () => { await clickBtn(c, u, 'Upscale ready') }, { preWait: 400, waitShowing: true })
    await expect(events).toContain('fade')
    await expect(events).toContain('fade:reader-enhanced-in')
    await expect(events.indexOf('fade')).toBeLessThan(events.indexOf('showing:true'))
    await waitFor(() => expect(serverImage(el)?.dataset.fade).toBeUndefined())
  },
}

export const ReadyUpscaleOnATurnDoesNotFade: Story = {
  args: { standby: true, server: READY },
  beforeEach: async () => {
    const restore = allowMotion()
    const warm = new Image()
    warm.src = await serverEnhancedUrl(READY.chapterId, 0, READY.model, READY.pageVersion)
    await warm.decode()
    return restore
  },
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await runFadeCheck(el, async () => { await clickBtn(c, u, 'Show page') }, { postWait: 300 })
    await expect(events).not.toContain('fade')
    await expect(events).toContain('showing:true')
  },
}

export const ReadyUpscaleStillLoadingOnATurnDoesNotFade: Story = {
  args: { standby: true, server: { ...READY, pageVersion: 'slow' } },
  beforeEach: allowMotion,
  parameters: {
    msw: [
      http.get(api('/reader/chapter/:id/page/:n/enhanced'), async () => {
        await delay(700)
        return new HttpResponse('<svg xmlns="http://www.w3.org/2000/svg" width="400" height="600"><rect width="400" height="600" fill="#ddd"/></svg>', { headers: { 'Content-Type': 'image/svg+xml' } })
      }),
    ],
  },
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await runFadeCheck(el, async () => { await clickBtn(c, u, 'Show page') }, { timeout: 3000, postWait: 100 })
    await expect(events).not.toContain('fade')
    await expect(events).toContain('showing:true')
  },
}

export const NoFadeUnderReducedMotion: Story = {
  args: { standby: false, readyLater: true },
  beforeEach: () => { const restore = allowMotion(); setA11yPref('reduceMotion', 'always'); return () => { setA11yPref('reduceMotion', 'system'); restore() } },
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await runFadeCheck(el, async () => { await clickBtn(c, u, 'Upscale ready') }, { preWait: 400, waitShowing: true, postWait: 100 })
    await expect(events).not.toContain('fade')
  },
}
