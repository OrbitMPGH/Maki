import { flushSync } from 'react-dom'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useNavMark } from './navMark'

function Nav({ at }: { at: string }) {
  const { list, mark } = useNavMark(at, 'a,b')
  return (
    <div ref={list} data-testid="nav" style={{ position: 'relative' }}>
      <span ref={mark} data-testid="mark" style={{ position: 'absolute' }} />
      {['a', 'b'].map((place) => (
        <a key={place} className="nav-link" data-active={place === at} style={{ display: 'block', height: 40 }}>
          {place}
        </a>
      ))}
    </div>
  )
}

let root: Root
let host: HTMLElement
const mark = () => host.querySelector<HTMLElement>('[data-testid="mark"]')!
const nav = () => host.querySelector<HTMLElement>('[data-testid="nav"]')!
const show = (at: string) => flushSync(() => root.render(<Nav at={at} />))

beforeEach(() => {
  // The test browser asks for less motion.
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches: false, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(() => {
  root.unmount()
  host.remove()
  vi.restoreAllMocks()
})

it('stands behind the open place without moving at first, then glides from the last one', () => {
  show('a')
  expect(mark().style).toMatchObject({ top: '0px', height: '40px' })
  expect(mark().getAnimations()).toHaveLength(0)
  show('b')
  expect(mark().style.top).toBe('40px')
  expect(mark().getAnimations()).toHaveLength(1)
  expect(Math.round(mark().getBoundingClientRect().top - nav().getBoundingClientRect().top)).toBe(0)
})

it('goes when no place in the list is open', () => {
  show('a')
  expect(nav().dataset.marked).toBe('')
  show('elsewhere')
  expect(nav().dataset.marked).toBeUndefined()
})
