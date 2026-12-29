import { useState } from 'react'
import { flushSync } from 'react-dom'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { switchView } from './viewSwitch'

const picture = (name: string) => `data:image/svg+xml,${encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="20" height="30" id="${name}"/>`)}`

let setView: (view: string) => void
function List() {
  const [view, set] = useState('grid')
  setView = set
  return (
    <div data-testid="list">
      <div className={view} key={view}>
        {[1, 2, 3].map((id) => (
          <div key={id} data-series-id={id} style={{ height: 40 }}>
            <div className="frame">
              <img src={picture(`${view}-${id}`)} alt="" />
            </div>
          </div>
        ))}
      </div>
    </div>
  )
}

let root: Root
let host: HTMLElement
const list = () => host.querySelector<HTMLElement>('[data-testid="list"]')!
const old = () => host.querySelector<HTMLElement>('.view-switch-old')

beforeEach(async () => {
  // The test browser asks for less motion.
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches: false, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  flushSync(() => root.render(<List />))
  await Promise.all([...host.querySelectorAll('img')].map((img) => img.decode()))
})
afterEach(() => {
  root.unmount()
  host.remove()
  vi.restoreAllMocks()
})

it('fades the old items out where they stood, under the classes that styled them', async () => {
  const top = host.querySelector('[data-series-id="2"]')!.getBoundingClientRect().top
  switchView(list(), () => setView('list'))
  expect(host.querySelectorAll('.list [data-series-id]')).toHaveLength(3)
  const items = old()!.querySelectorAll<HTMLElement>('.grid > *')
  expect(items).toHaveLength(3)
  expect(items[1].style.top).toBe(`${top}px`)
  expect(old()!.querySelector('[data-series-id]')).toBeNull()
  await vi.waitFor(() => expect(old()).toBeNull(), 2000)
})

it('lends the old picture until the new one is in', async () => {
  const complete = vi.spyOn(HTMLImageElement.prototype, 'complete', 'get').mockReturnValue(false)
  switchView(list(), () => setView('list'))
  complete.mockRestore()
  const frame = host.querySelector<HTMLElement>('.list .frame')!
  expect(frame.style.background).toContain('grid-1')
  await vi.waitFor(() => expect(frame.style.background).toBe(''), 2000)
})

it('only changes the view with reduced motion', () => {
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches: true, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
  switchView(list(), () => flushSync(() => setView('list')))
  expect(old()).toBeNull()
  expect(host.querySelector('.list')).toBeTruthy()
})

it('keeps the old view standing until the new one is in its place', async () => {
  let arrive = () => {}
  switchView(list(), () => setView('list'), () => new Promise((resolve) => (arrive = resolve)))
  await new Promise((resolve) => setTimeout(resolve, 300))
  const fresh = host.querySelector('.list')!
  expect(getComputedStyle(old()!).opacity).toBe('1')
  expect(getComputedStyle(fresh).opacity).toBe('0')
  arrive()
  await vi.waitFor(() => expect(old()).toBeNull(), 2000)
  expect(getComputedStyle(fresh).opacity).toBe('1')
  expect(list().style.pointerEvents).toBe('')
})

it('lets the next switch end one that still waits', async () => {
  switchView(list(), () => setView('list'), () => new Promise(() => {}))
  switchView(list(), () => setView('table'))
  expect(host.querySelectorAll('.view-switch-old')).toHaveLength(1)
  await vi.waitFor(() => expect(old()).toBeNull(), 2000)
  expect(getComputedStyle(host.querySelector('.table')!).opacity).toBe('1')
})
