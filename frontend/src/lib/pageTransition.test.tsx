import { Activity, useEffect } from 'react'
import { flushSync } from 'react-dom'
import { createRoot, type Root } from 'react-dom/client'
import { Link, Route, Routes, unstable_HistoryRouter as HistoryRouter, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import '../theme.css'
import { appHistory, handedCover, PageTransitionCommit, rememberCoverFlight } from './pageTransition'

const PICTURE = `data:image/svg+xml,${encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="200" height="300"/>')}`
const start = window.location.href

/** Ids the list no longer shows. */
let gone: string[] = []
let drawn: string[] = []
let posterLeft = 40
let kept = false
let onSeries = () => {}

function Library() {
  useEffect(() => void drawn.push('library'), [])
  return (
    <div>
      {['7', '8'].filter((id) => !gone.includes(id)).map((id, i) => (
        <div key={id} style={{ position: 'absolute', left: 300 + i * 150, top: 200 }}>
          <Link to={`/series/${id}`} aria-label={id} style={{ display: 'block', width: 100, height: 150 }}>
            <img src={PICTURE} alt="" style={{ width: 100, height: 150 }} />
          </Link>
          <span className="cover-title">Title {id}</span>
        </div>
      ))}
    </div>
  )
}
/** Hidden rather than let go of while another page shows, as KeptPages does. */
function KeptLibrary() {
  const { pathname } = useLocation()
  return kept ? <Activity mode={pathname === '/library' ? 'visible' : 'hidden'}><Library /></Activity> : null
}
function Series() {
  useEffect(() => void drawn.push('series'), [])
  onSeries()
  return (
    <div>
      <img className="series-hero-poster" src={PICTURE} alt="" style={{ position: 'absolute', left: posterLeft, top: 60, width: 200, height: 300 }} />
    </div>
  )
}

let root: Root
let host: HTMLElement
const link = (id: string) => host.querySelector<HTMLElement>(`a[href="/series/${id}"]`)!
const ghosts = () => [...document.querySelectorAll<HTMLElement>('.cover-ghost')]
const poster = () => host.querySelector<HTMLElement>('img.series-hero-poster')
const lingering = () => document.querySelector<HTMLElement>('[data-lingering]')
const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))
/** Nothing in the air, and no cover left hidden. */
const calm = () =>
  vi.waitFor(() => {
    expect(ghosts()).toHaveLength(0)
    expect(document.querySelectorAll('[data-cover-landing], [data-lingering]')).toHaveLength(0)
    const page = [...(host.querySelector('main')?.children ?? [])].find((el) => el.getClientRects().length > 0)
    if (!page) return
    expect(page.getAnimations()).toHaveLength(0)
    expect(getComputedStyle(page).opacity).toBe('1')
  }, 3000)

async function open() {
  // The test browser asks for less motion.
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches: false, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
  gone = []
  drawn = []
  posterLeft = 40
  localStorage.removeItem('maki-poster-place')
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  flushSync(() =>
    root.render(
      <HistoryRouter history={appHistory as never}>
        <main id="main">
          <KeptLibrary />
          <Routes>
            <Route path="/library" element={kept ? null : <Library />} />
            <Route path="/series/:id" element={<Series />} />
            <Route path="/health" element={<div>Health</div>} />
          </Routes>
        </main>
        <PageTransitionCommit />
      </HistoryRouter>,
    ),
  )
  // Heard by the app, which keeps track of the page it shows.
  appHistory.replace('/library')
  await vi.waitFor(() => expect(link('7')).toBeTruthy())
  await calm()
}
beforeEach(async () => {
  kept = false
  onSeries = () => {}
  await open()
})
afterEach(async () => {
  await calm()
  root.unmount()
  host.remove()
  window.history.replaceState(null, '', start)
  vi.restoreAllMocks()
})

it('takes off in the press itself, before the new page is drawn, once the place is known', async () => {
  link('7').click()
  await calm()
  appHistory.go(-1)
  await vi.waitFor(() => expect(link('7')).toBeTruthy())
  await calm()

  drawn = []
  link('8').click()
  const [ghost] = ghosts()
  expect(ghost.getAnimations()).toHaveLength(1)
  expect(Math.round(ghost.getBoundingClientRect().left)).toBe(450)
  expect(drawn).toEqual([])
  expect(link('8').querySelector('img')).toHaveAttribute('data-cover-landing')
})

it('hands the picture and the title to the page it opens', async () => {
  link('7').click()
  expect(handedCover('7')).toEqual({ src: PICTURE, title: 'Title 7' })
  expect(handedCover('8')).toBeNull()
  await calm()
  appHistory.go(-1)
  await vi.waitFor(() => expect(link('7')).toBeTruthy())
  expect(handedCover('7')).toBeNull()
})

it('lands where the poster really is when that has moved since the last time', async () => {
  link('7').click()
  await calm()
  appHistory.go(-1)
  await vi.waitFor(() => expect(link('7')).toBeTruthy())
  await calm()
  posterLeft = 240
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  await vi.waitFor(() => expect(Math.round(ghosts()[0].getBoundingClientRect().left)).toBe(240))
})

it('opens the series once for two presses, so one Back leaves it', async () => {
  const push = vi.spyOn(window.history, 'pushState')
  link('7').click()
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  expect(push).toHaveBeenCalledTimes(1)
  await calm()
  appHistory.go(-1)
  await vi.waitFor(() => expect(link('7')).toBeTruthy())
})

it('goes where the second press says when another cover is pressed on the way', async () => {
  link('7').click()
  link('8').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  expect(appHistory.location.pathname).toBe('/series/8')
  await calm()
})

it('brings the old page back when Back comes in the middle', async () => {
  link('7').click()
  appHistory.go(-1)
  await wait(50)
  await calm()
  expect(link('7')).toBeTruthy()
  expect(poster()).toBeNull()
})

it('flies no cover to a series that opens at its chapters, and hands it over all the same', async () => {
  rememberCoverFlight(7, link('7'))
  appHistory.push('/series/7?tab=chapters')
  expect(ghosts()).toHaveLength(0)
  expect(handedCover('7')).toEqual({ src: PICTURE, title: 'Title 7' })
  await calm()
})

it('fades when the card is no longer there to go back to', async () => {
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  await calm()
  gone = ['7']
  appHistory.go(-1)
  await vi.waitFor(() => expect(link('8')).toBeTruthy())
  await calm()
})

it('takes the cover away with the series page when the next page has no card for it', async () => {
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  await calm()
  appHistory.push('/health')
  await vi.waitFor(() => expect(poster()).toBeNull())
  const drawnAt = performance.now()
  await vi.waitFor(() => expect(ghosts()[0]?.style.zIndex).toBe('-1'), { interval: 5 })
  expect(performance.now() - drawnAt).toBeLessThan(150)
  await calm()
})

it('flies from a remembered cover, and lets go of it for any other page', async () => {
  rememberCoverFlight(8, link('8'))
  appHistory.push('/series/8')
  expect(Math.round(ghosts()[0].getBoundingClientRect().left)).toBe(450)
  await vi.waitFor(() => expect(poster()).toBeTruthy())
})

it('stands the old page under the new one until it has faded, on the spot and out of reach', async () => {
  const before = link('8').getBoundingClientRect()
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  const old = lingering()!
  expect(old.inert).toBe(true)
  expect(getComputedStyle(old).zIndex).toBe('-1')
  const now = old.querySelector('a[href="/series/8"]')!.getBoundingClientRect()
  expect([now.left, now.top]).toEqual([before.left, before.top])
  await calm()
  expect(old.isConnected).toBe(false)
})

it('hands a kept page back as it was, also when Back comes while it fades', async () => {
  root.unmount()
  host.remove()
  kept = true
  await open()
  const page = link('7').closest<HTMLElement>('main > div')!
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  expect(lingering()).toBe(page)
  expect(page.getClientRects()).not.toHaveLength(0)
  await calm()
  expect(page.getClientRects()).toHaveLength(0)
  expect(page.inert).toBe(false)

  appHistory.go(-1)
  await vi.waitFor(() => expect(page.getClientRects()).not.toHaveLength(0))
  await calm()
  link('8').click()
  await vi.waitFor(() => expect(lingering()).toBe(page))
  appHistory.go(-1)
  await vi.waitFor(() => expect(poster()).toBeNull())
  await calm()
  expect(getComputedStyle(page).position).toBe('static')
  expect(page.inert).toBe(false)
})

it('hides the cover of the page it leaves when Back comes while the copy still flies', async () => {
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  const shown = poster()!
  expect(ghosts()).toHaveLength(1)
  appHistory.go(-1)
  await vi.waitFor(() => expect(appHistory.location.pathname).toBe('/library'), { interval: 1 })
  expect(shown).toHaveAttribute('data-cover-landing')
  expect(ghosts()).toHaveLength(1)
  await calm()
})

it('hides that cover as well when Back comes just before the series is drawn', async () => {
  const state = window.history.state
  let marked: boolean | undefined
  onSeries = () => {
    // Back, heard while React draws the series.
    onSeries = () => {}
    window.history.replaceState(state, '', '/library')
    window.dispatchEvent(new PopStateEvent('popstate', { state }))
    const seen = new MutationObserver(() => {
      if (!poster()) return
      marked = poster()!.hasAttribute('data-cover-landing')
      seen.disconnect()
    })
    seen.observe(host, { childList: true, subtree: true })
  }
  link('7').click()
  await vi.waitFor(() => expect(marked).toBeDefined())
  expect(marked).toBe(true)
  await vi.waitFor(() => expect(link('7')).toBeTruthy())
  await calm()
})

it('keeps the page Back goes to in sight until it is drawn again', async () => {
  root.unmount()
  host.remove()
  kept = true
  await open()
  const page = link('7').closest<HTMLElement>('main > div')!
  link('7').click()
  await vi.waitFor(() => expect(lingering()).toBe(page))
  const gaps: number[] = []
  appHistory.go(-1)
  await vi.waitFor(() => expect(appHistory.location.pathname).toBe('/library'), { interval: 1 })
  for (let frame = 0; frame < 12; frame++) {
    gaps.push(page.getClientRects().length)
    await new Promise((resolve) => requestAnimationFrame(resolve))
  }
  expect(gaps).not.toContain(0)
  await calm()
  expect(getComputedStyle(page).position).toBe('static')
  expect(page.inert).toBe(false)
})

it('only brings the page back up when Back comes before the series was drawn', async () => {
  const page = link('7').closest<HTMLElement>('main > div')!
  const animate = vi.spyOn(page, 'animate')
  // The series is drawn from the next frame on, so that one waits for Back.
  const held: FrameRequestCallback[] = []
  const frames = vi.spyOn(window, 'requestAnimationFrame').mockImplementation((run) => held.push(run))
  link('7').click()
  appHistory.go(-1)
  await vi.waitFor(() => expect(window.location.pathname).toBe('/library'), { interval: 1 })
  await wait(0)
  frames.mockRestore()
  for (const run of held) requestAnimationFrame(run)
  await wait(50)
  await calm()
  expect(drawn).not.toContain('series')
  const starts = animate.mock.calls.map(([frames]) =>
    Array.isArray(frames) ? frames[0].opacity : (frames!.opacity as number[])[0],
  )
  expect(starts.length).toBeGreaterThan(0)
  expect(Math.min(...starts.map(Number))).toBeGreaterThan(0.4)
})
