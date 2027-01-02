import { act, useRef } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { useFoldOnScroll } from './useFoldOnScroll'

function Strip() {
  const ref = useRef<HTMLDivElement>(null)
  const folded = useFoldOnScroll(ref, true)
  return (
    <div ref={ref} id="strip" style={{ position: 'fixed', bottom: 0 }}>
      {folded ? 'folded' : 'there'}
      <button type="button">Read</button>
    </div>
  )
}

let host: HTMLElement
let root: Root

const strip = () => document.getElementById('strip')!.firstChild!.textContent

/** Where the page is scrolled to, by hand or by script. */
async function scrollTo(top: number, how: 'hand' | 'script' = 'hand') {
  if (how === 'hand') window.dispatchEvent(new WheelEvent('wheel'))
  const scrolled = new Promise((resolve) => window.addEventListener('scroll', resolve, { capture: true, once: true }))
  window.scrollTo(0, top)
  await act(async () => {
    await scrolled
  })
}
const still = () => new Promise((resolve) => setTimeout(resolve, 250))

beforeEach(async () => {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  await act(async () =>
    root.render(
      <>
        <div style={{ height: 4000 }} />
        <Strip />
        <nav className="phone-bar" style={{ position: 'fixed', bottom: 0 }}>
          <button type="button">Menu</button>
        </nav>
      </>,
    ),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  window.scrollTo(0, 0)
  await still()
})

test('down folds it, a little way up does not bring it back, and further up does', async () => {
  await scrollTo(400)
  expect(strip()).toBe('folded')
  await scrollTo(385)
  expect(strip()).toBe('folded')
  await scrollTo(370)
  expect(strip()).toBe('there')
  await scrollTo(385)
  expect(strip()).toBe('there')
  await scrollTo(400)
  expect(strip()).toBe('folded')
})

test('it is always there near the top', async () => {
  await scrollTo(70)
  expect(strip()).toBe('there')
  await scrollTo(400)
  expect(strip()).toBe('folded')
  await still()
  await scrollTo(75, 'script')
  expect(strip()).toBe('there')
})

test('a jump made by script leaves it as it was', async () => {
  await scrollTo(1500, 'script')
  expect(strip()).toBe('there')
  await scrollTo(1510)
  expect(strip()).toBe('there')
  await scrollTo(1540)
  expect(strip()).toBe('folded')
  await still()
  await scrollTo(600, 'script')
  expect(strip()).toBe('folded')
})

test('it never folds with the focus in it, and comes back for a keyboard in the bar', async () => {
  const inStrip = document.querySelector<HTMLElement>('#strip button')!
  inStrip.focus()
  await scrollTo(400)
  expect(strip()).toBe('there')
  inStrip.blur()
  await scrollTo(500)
  expect(strip()).toBe('folded')
  await act(async () => document.querySelector<HTMLElement>('.phone-bar button')!.focus({ preventScroll: true }))
  expect(strip()).toBe('there')
})
