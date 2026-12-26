import { act, useRef } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, test, vi } from 'vitest'
import { useFoldOnScroll } from './useFoldOnScroll'

// Read once, as the module loads: the installed iOS app scrolls <main>.
vi.hoisted(() => localStorage.setItem('inner-scroll', '1'))

function Strip() {
  const ref = useRef<HTMLOutputElement>(null)
  return <output ref={ref}>{useFoldOnScroll(ref, true) ? 'folded' : 'there'}</output>
}

test('it follows the page that scrolls in <main>', async () => {
  const host = document.createElement('div')
  document.body.append(host)
  const root = createRoot(host)
  await act(async () =>
    root.render(
      <>
        <main id="main" style={{ height: 600, overflow: 'auto' }}>
          <div style={{ height: 3000 }} />
        </main>
        <Strip />
      </>,
    ),
  )
  const main = document.getElementById('main')!
  const scrollTo = async (top: number) => {
    window.dispatchEvent(new Event('touchmove'))
    const scrolled = new Promise((resolve) => main.addEventListener('scroll', resolve, { once: true }))
    main.scrollTo(0, top)
    await act(async () => {
      await scrolled
    })
  }
  const strip = () => document.querySelector('output')!.textContent

  await scrollTo(400)
  expect(strip()).toBe('folded')
  await scrollTo(370)
  expect(strip()).toBe('there')

  await act(async () => root.unmount())
  host.remove()
  localStorage.removeItem('inner-scroll')
})
