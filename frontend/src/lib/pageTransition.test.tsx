import { useEffect } from 'react'
import { flushSync } from 'react-dom'
import { createRoot, type Root } from 'react-dom/client'
import { Link, Route, Routes, unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import '../theme.css'
import { appHistory, handedCover, PageTransitionCommit, rememberCoverFlight } from './pageTransition'

const PICTURE = `data:image/svg+xml,${encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="200" height="300"/>')}`
const start = window.location.href

/** Ids the list no longer shows. */
let gone: string[] = []
let drawn: string[] = []
let posterLeft = 40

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
function Series() {
  useEffect(() => void drawn.push('series'), [])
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
const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))
/** Nothing in the air, and no cover left hidden. */
const calm = () =>
  vi.waitFor(() => {
    expect(ghosts()).toHaveLength(0)
    expect(document.querySelectorAll('[data-cover-landing]')).toHaveLength(0)
    const page = host.querySelector('main')?.firstElementChild
    if (!page) return
    expect(page.getAnimations()).toHaveLength(0)
    expect(getComputedStyle(page).opacity).toBe('1')
  }, 3000)

beforeEach(async () => {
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
          <Routes>
            <Route path="/library" element={<Library />} />
            <Route path="/series/:id" element={<Series />} />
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

it('fades when the card is no longer there to go back to', async () => {
  link('7').click()
  await vi.waitFor(() => expect(poster()).toBeTruthy())
  await calm()
  gone = ['7']
  appHistory.go(-1)
  await vi.waitFor(() => expect(link('8')).toBeTruthy())
  await calm()
})

it('flies from a remembered cover, and lets go of it for any other page', async () => {
  rememberCoverFlight(8, link('8'))
  appHistory.push('/series/8')
  expect(Math.round(ghosts()[0].getBoundingClientRect().left)).toBe(450)
  await vi.waitFor(() => expect(poster()).toBeTruthy())
})
