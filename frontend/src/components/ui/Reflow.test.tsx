import { act, useRef } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { Reflow } from './Reflow'

const ALL = ['a', 'b', 'c', 'd']
const id = (name: string) => `test:${name}`

function List({ names }: { names: string[] }) {
  const ref = useRef<HTMLUListElement>(null)
  return (
    <main>
      <h2>Shelf</h2>
      <ul ref={ref} style={{ listStyle: 'none', margin: 0, padding: 0 }}>
        <Reflow within={ref} kind="row">
          {names.map((name) => (
            <li key={name} data-reflow={id(name)} style={{ height: 40 }}>
              {name}
              <button data-reflow-focus>Remove {name}</button>
            </li>
          ))}
        </Reflow>
      </ul>
    </main>
  )
}

let root: Root
let host: HTMLElement

beforeEach(async () => {
  // The unit browser asks for reduced motion, and most of these are about the motion.
  still(false)
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  await show(ALL)
})

afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  forget(...ALL.map(id))
  vi.restoreAllMocks()
})

const still = (matches: boolean) =>
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
const show = (names: string[]) => act(async () => root.render(<List names={names} />))
const live = () => [...host.querySelectorAll<HTMLElement>('[data-reflow]')].map((item) => item.dataset.reflow)
const ghosts = () => [...host.querySelectorAll<HTMLElement>('li[aria-hidden]')]
const item = (name: string) => host.querySelector<HTMLElement>(`[data-reflow="${id(name)}"]`)!
const button = (name: string) => item(name).querySelector('button')!
const moving = (name: string) => item(name).getAnimations().length > 0
const settled = () => vi.waitFor(() => expect(ghosts()).toHaveLength(0))

it('fades what the user removed where it was, out of reach, and slides the rest up', async () => {
  const { top } = item('b').getBoundingClientRect()
  willLeave(id('b'))
  await show(['a', 'c', 'd'])

  expect(live()).toEqual(['a', 'c', 'd'].map(id))
  const [ghost] = ghosts()
  expect(ghost.textContent).toContain('b')
  expect(ghost.inert).toBe(true)
  expect(Math.abs(ghost.getBoundingClientRect().top - top)).toBeLessThan(1)
  expect(moving('c')).toBe(true)
  expect(moving('a')).toBe(false)
  await settled()
})

it('leaves a change nobody made alone', async () => {
  await show(['a', 'd'])
  expect(ghosts()).toHaveLength(0)
  expect(moving('d')).toBe(false)
})

it('fades in what fills the end once something has left, and only then', async () => {
  await show(['a', 'b', 'c'])
  await show(['a', 'b', 'c', 'd'])
  expect(moving('d')).toBe(false)
  await show(['a', 'b', 'c'])
  willLeave(id('a'))
  await show(['b', 'c', 'd'])
  expect(getComputedStyle(item('d')).opacity).toBe('0')
  await vi.waitFor(() => expect(moving('d')).toBe(false))
  expect(getComputedStyle(item('d')).opacity).toBe('1')
  await settled()
})

it('answers a mark once', async () => {
  willLeave(id('b'))
  await show(['a', 'c', 'd'])
  await settled()
  await show(ALL)
  await show(['a', 'c', 'd'])
  expect(ghosts()).toHaveLength(0)
})

it('opens the gap again and points at what came back', async () => {
  willLeave(id('b'))
  await show(['a', 'c', 'd'])
  await settled()
  willReturn(id('b'))
  await show(ALL)
  expect(item('b').getAttribute('data-reflow-back')).toBe('row')
  expect(moving('c')).toBe(true)
})

it('takes an item back before it had finished leaving', async () => {
  willLeave(id('b'))
  await show(['a', 'c', 'd'])
  expect(ghosts()).toHaveLength(1)
  willReturn(id('b'))
  await show(ALL)
  expect(ghosts()).toHaveLength(0)
  expect(live()).toEqual(ALL.map(id))
  expect(host.querySelectorAll('li')).toHaveLength(ALL.length)
})

it('puts back what the server refused to remove, without pointing at it', async () => {
  willLeave(id('b'))
  await show(['a', 'c', 'd'])
  forget(id('b'))
  await show(ALL)
  expect(ghosts()).toHaveLength(0)
  expect(item('b').hasAttribute('data-reflow-back')).toBe(false)
})

it('lets two leave at once, and a second while the first is going', async () => {
  willLeave(id('a'), id('c'))
  await show(['b', 'd'])
  expect(ghosts()).toHaveLength(2)
  willLeave(id('b'))
  await show(['d'])
  expect(ghosts().map((ghost) => ghost.textContent![0]).sort()).toEqual(['a', 'b', 'c'])
  await settled()
  expect(live()).toEqual([id('d')])
  expect(host.querySelectorAll('li')).toHaveLength(1)
})

it('moves the focus to the next item, the one before, then the heading', async () => {
  button('c').focus()
  willLeave(id('c'))
  await show(['a', 'b', 'd'])
  expect(document.activeElement).toBe(button('d'))
  willLeave(id('d'))
  await show(['a', 'b'])
  expect(document.activeElement).toBe(button('b'))
  willLeave(id('a'), id('b'))
  await show([])
  expect(document.activeElement).toBe(host.querySelector('h2'))
})

it('only points under reduced motion', async () => {
  still(true)
  willLeave(id('b'))
  await show(['a', 'c', 'd'])
  expect(ghosts()).toHaveLength(0)
  expect(moving('c')).toBe(false)
  willReturn(id('b'))
  await show(ALL)
  expect(moving('b')).toBe(false)
  expect(item('b').getAttribute('data-reflow-back')).toBe('row')
})

it('leaves a list alone on a page that is not on screen', async () => {
  button('b').focus()
  host.style.display = 'none'
  willLeave(id('b'))
  await show(ALL.filter((name) => name !== 'b'))
  expect(ghosts()).toHaveLength(0)
  expect(live()).toEqual(ALL.filter((name) => name !== 'b').map(id))
})
