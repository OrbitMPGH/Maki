import { useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { flushSync } from 'react-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { forget, willLeave } from './reflow'
import { slideTo } from './slideTo'

interface Shown {
  names: string[]
  groupBy?: string
}

let show: (next: Shown) => void
/** What the button does. Pressed for real, as React commits a click before the browser draws. */
let onPress = () => {}

function List({ first }: { first: Shown }) {
  const [shown, setShown] = useState(first)
  show = setShown
  return (
    <>
      <button onClick={() => onPress()} style={{ position: 'fixed', bottom: 0 }}>
        Press
      </button>
      <div data-testid="list">
        <div data-group-by={shown.groupBy}>
          {shown.groupBy && <h3 data-slide="one">One</h3>}
          {shown.names.map((name) => (
            <div key={name} data-reflow={`test:${name}`} style={{ height: 40 }}>
              {name}
            </div>
          ))}
        </div>
      </div>
    </>
  )
}

let root: Root
let host: HTMLElement
const still = (matches: boolean) =>
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
const mount = (first: Shown) => flushSync(() => root.render(<List first={first} />))

beforeEach(() => {
  still(false)
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  mount({ names: ['a', 'b', 'c', 'd'] })
})
afterEach(() => {
  root.unmount()
  host.remove()
  forget('test:b')
  vi.restoreAllMocks()
})

const list = () => host.querySelector<HTMLElement>('[data-testid="list"]')!
const item = (name: string) => host.querySelector<HTMLElement>(`[data-reflow="test:${name}"]`)!
const top = (el: HTMLElement) => Math.round(el.getBoundingClientRect().top)
const ghosts = () => [...host.querySelectorAll<HTMLElement>('[aria-hidden="true"]')]
const timing = (el: HTMLElement) => el.getAnimations()[0]?.effect?.getTiming()
/** One press, and everything it does before the browser draws. */
const press = async (...all: Shown[]) => {
  onPress = () => {
    for (const next of all) slideTo(list(), () => show(next))
  }
  host.querySelector('button')!.click()
  for (let i = 0; i < 5; i++) await Promise.resolve()
}

describe('a press that sorts or filters', () => {
  it('draws what stays where it was, and slides it from there', async () => {
    const [a, d] = [top(item('a')), top(item('d'))]
    await press({ names: ['d', 'b', 'c', 'a'] })
    expect(top(item('a'))).toBe(a)
    expect(top(item('d'))).toBe(d)
    expect(timing(item('a'))?.duration).toBe(250)
    expect(item('b').getAnimations()).toHaveLength(0)
    await Promise.all([item('a'), item('d')].map((el) => el.getAnimations()[0].finished))
    expect(top(item('d'))).toBe(a)
  })

  it('fades out what goes, out of reach, and fades in what is new', async () => {
    const b = top(item('b'))
    await press({ names: ['a', 'c', 'd', 'e'] })
    const [ghost] = ghosts()
    expect(ghost.textContent).toBe('b')
    expect(ghost.inert).toBe(true)
    expect(ghost.dataset.reflow).toBeUndefined()
    expect(top(ghost)).toBe(b)
    expect(timing(ghost)?.duration).toBe(120)
    expect(timing(item('e'))).toMatchObject({ duration: 180, delay: 60 })
    await vi.waitFor(() => expect(ghosts()).toHaveLength(0))
    expect(item('c').parentElement!.style.position).toBe('')
  })

  it('starts a second press from where the items are drawn', async () => {
    await press({ names: ['d', 'b', 'c', 'a'] })
    const run = item('a').getAnimations()[0]
    run.pause()
    run.currentTime = 100
    const between = top(item('a'))
    await press({ names: ['a', 'b', 'c', 'd'] })
    expect(Math.abs(top(item('a')) - between)).toBeLessThanOrEqual(1)
    expect(item('a').getAnimations()).toHaveLength(1)
  })

  it('takes several changes of one press together', async () => {
    await press({ names: ['b', 'a', 'c', 'd'] }, { names: ['c', 'b', 'a', 'd'] })
    expect(item('a').getAnimations()).toHaveLength(1)
    // Where it was, not where the first of the two put it.
    expect(item('b').getAnimations()).toHaveLength(0)
  })
})

describe('a list that is another one', () => {
  it('cross-fades when most of the screen is new', async () => {
    await press({ names: ['a', 'x', 'y', 'z'] })
    for (const name of ['a', 'x', 'y', 'z']) expect(timing(item(name))?.duration).toBe(180)
    expect(timing(item('a'))?.delay).toBe(0)
  })

  it('fades out what is only far away now, as a copy', async () => {
    const many = Array.from({ length: 200 }, (_, i) => `n${i}`)
    root.unmount()
    root = createRoot(host)
    mount({ names: many })
    const first = item('n0')
    const where = top(first)
    await press({ names: [...many].reverse() })
    const ghost = ghosts().find((el) => el.textContent === 'n0')!
    expect(ghost).not.toBe(first)
    expect(top(ghost)).toBe(where)
    expect(timing(ghost)?.duration).toBe(180)
    expect(item('n0')).toBe(first)
    await vi.waitFor(() => expect(ghosts()).toHaveLength(0))
  })

  it('cross-fades when it is grouped another way', async () => {
    await press({ names: ['a', 'b', 'c', 'd'], groupBy: 'type' })
    expect(timing(item('a'))?.duration).toBe(180)
    expect(new KeyframeEffect(item('a').getAnimations()[0].effect as KeyframeEffect).getKeyframes()[0].transform).toBeUndefined()
  })
})

describe('nothing moves', () => {
  it('that is off the screen before and after', async () => {
    const many = Array.from({ length: 200 }, (_, i) => `n${i}`)
    root.unmount()
    root = createRoot(host)
    mount({ names: many })
    const below = many.filter((name) => top(item(name)) > innerHeight + 80)
    await press({ names: many.slice(1) })
    expect(item('n1').getAnimations()).toHaveLength(1)
    for (const name of below.slice(0, 5)) expect(item(name).getAnimations()).toHaveLength(0)
  })

  it('under reduced motion', async () => {
    still(true)
    await press({ names: ['d', 'b', 'c', 'a'] })
    expect(item('a').getAnimations()).toHaveLength(0)
    expect(top(item('d'))).toBeLessThan(top(item('a')))
  })

  it('while Reflow has an item to take out', async () => {
    willLeave('test:b')
    await press({ names: ['d', 'c', 'a'] })
    expect(item('a').getAnimations()).toHaveLength(0)
    expect(ghosts()).toHaveLength(0)
  })

  it('in a list that is not there', () => {
    const change = vi.fn()
    slideTo(null, change)
    expect(change).toHaveBeenCalledOnce()
  })

  it('on a change nobody pressed for', () => {
    flushSync(() => show({ names: ['d', 'c', 'b', 'a'] }))
    expect(item('a').getAnimations()).toHaveLength(0)
  })
})

it('goes to the top of a list that is much shorter than the place the page was scrolled to', async () => {
  const many = Array.from({ length: 120 }, (_, i) => `n${i}`)
  root.unmount()
  root = createRoot(host)
  mount({ names: many })
  window.scrollTo(0, 3000)
  expect(window.scrollY).toBe(3000)
  await press({ names: many.slice(0, 30) })
  expect(Math.abs(top(list()))).toBeLessThanOrEqual(1)
  window.scrollTo(0, 0)
})
