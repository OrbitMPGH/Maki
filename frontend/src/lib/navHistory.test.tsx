import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter, useNavigate } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { onScrollRestored, ScrollMemory, useKeptWithScroll } from './navHistory'
import { SCROLL_PREFIX } from './pageState'

vi.mock('../nav', () => ({ pageTitle: () => null }))

let root: Root
let kept: number | null
let keep: (value: number) => void
let go: (to: string) => void

function Table() {
  ;[kept, keep] = useKeptWithScroll('chapters')
  go = useNavigate()
  return null
}

const open = async () => {
  root = createRoot(document.createElement('div'))
  await act(async () => root.render(<MemoryRouter initialEntries={['/series/7']}><Table /></MemoryRouter>))
}
beforeEach(() => sessionStorage.clear())
afterEach(() => act(async () => root.unmount()))

it('brings a number back together with the scroll offset, and not without one', async () => {
  await open()
  expect(kept).toBeNull()
  keep(3)
  await act(async () => root.unmount())

  // Left at the very top: there is no place to go back to.
  await open()
  expect(kept).toBeNull()
  await act(async () => root.unmount())

  sessionStorage.setItem(`${SCROLL_PREFIX}default:/series/7`, '900')
  await open()
  expect(kept).toBe(3)
})

it('keeps it under the entry the address moved on to', async () => {
  await open()
  await act(async () => go('/series/7?tab=chapters'))
  keep(4)
  const slots = Object.keys(sessionStorage).filter((key) => key.endsWith(':chapters'))
  expect(slots).toHaveLength(1)
  expect(slots[0]).not.toContain(':default:')
})

it('lets a page that knows a better place keep it', async () => {
  let y = 0
  const frames: FrameRequestCallback[] = []
  vi.stubGlobal('scrollTo', (_: number, top: number) => void (y = top))
  vi.stubGlobal('requestAnimationFrame', (then: FrameRequestCallback) => frames.push(then))
  vi.spyOn(window, 'scrollY', 'get').mockImplementation(() => y)
  // The chapter list, whose rows stand further down than when the page was left.
  const heard = vi.fn(() => void (y = 2410))
  const stop = onScrollRestored(heard)
  sessionStorage.setItem(`${SCROLL_PREFIX}default:/series/7`, '580')
  root = createRoot(document.createElement('div'))
  await act(async () => root.render(<MemoryRouter initialEntries={['/series/7']}><ScrollMemory /></MemoryRouter>))
  while (frames.length > 0 && heard.mock.calls.length < 20) frames.shift()!(performance.now())
  expect(y).toBe(2410)
  expect(heard).toHaveBeenCalledOnce()
  stop()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})
