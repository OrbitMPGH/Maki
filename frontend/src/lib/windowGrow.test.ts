import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { growInto, pressedCover, shrinkInto } from './windowGrow'

const picture = (name: string) => `data:image/svg+xml,${encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="20" height="30" id="${name}"/>`)}`

let host: HTMLElement
beforeEach(async () => {
  // The test browser asks for less motion.
  vi.spyOn(window, 'matchMedia').mockImplementation(
    (media) => ({ matches: false, media, addEventListener: () => undefined, removeEventListener: () => undefined }) as unknown as MediaQueryList,
  )
  host = document.createElement('div')
  host.innerHTML = `
    <div class="row" style="overflow: hidden; width: 300px; display: flex">
      <div class="card"><div class="frame" style="overflow: hidden; width: 100px; height: 150px"><img src="${picture('a')}" style="width: 100%; height: 100%"></div><button>A</button></div>
      <div class="card" style="margin-inline-start: 400px"><img src="${picture('b')}" style="width: 100px; height: 150px"><button>B</button></div>
    </div>
    <div class="window" style="position: fixed; inset: 200px auto auto 100px; width: 400px; height: 400px">
      <img class="poster" src="${picture('large')}" style="width: 200px; height: 300px">
    </div>`
  document.body.append(host)
  await Promise.all([...host.querySelectorAll('img')].map((img) => img.decode()))
})
afterEach(() => {
  host.remove()
  vi.restoreAllMocks()
})

const button = (name: string) => [...host.querySelectorAll('button')].find((el) => el.textContent === name)!
const poster = () => host.querySelector<HTMLImageElement>('.poster')!
const frame = () => host.querySelector<HTMLElement>('.window')!
const ghost = () => document.querySelector<HTMLElement>('.cover-ghost')
const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

it('finds the picture of this title beside the press, and only that one', () => {
  button('A').click()
  expect(pressedCover({ coverUrl: picture('a') })?.el).toBe(host.querySelector('.frame'))
  expect(pressedCover({ coverUrl: picture('c') })).toBeNull()
})

it('leaves out a cover scrolled out of its row', () => {
  button('B').click()
  expect(pressedCover({ coverUrl: picture('b') })).toBeNull()
})

it('grows into the poster, then shows both covers again', async () => {
  button('A').click()
  const cover = pressedCover({ coverUrl: picture('a') })!
  growInto({ cover, poster: poster(), frame: frame(), words: [] })
  expect(ghost()!.getBoundingClientRect().width).toBeCloseTo(100, 0)
  expect(poster().style.visibility).toBe('hidden')
  await wait(700)
  expect(ghost()).toBeNull()
  expect(poster().style.visibility).toBe('')
  expect(cover.img.style.visibility).toBe('')
})

it('lands on the open place of a window that is still moving in', async () => {
  frame().style.transform = 'translateY(-30px)'
  button('A').click()
  growInto({ cover: pressedCover({ coverUrl: picture('a') })!, poster: poster(), frame: frame(), words: [] })
  expect(ghost()!.style.top).toBe('200px')
  await wait(700)
})

it('turns back in the air when the window closes at once', async () => {
  button('A').click()
  const cover = pressedCover({ coverUrl: picture('a') })!
  const stop = growInto({ cover, poster: poster(), frame: frame(), words: [] })
  await wait(60)
  stop()
  shrinkInto(cover, poster())
  await wait(700)
  expect(ghost()).toBeNull()
  expect(cover.img.style.visibility).toBe('')
  expect(poster().style.visibility).toBe('')
})

it('stays put when its card is gone', () => {
  button('A').click()
  const cover = pressedCover({ coverUrl: picture('a') })!
  host.querySelector('.row')!.remove()
  shrinkInto(cover, poster())
  expect(ghost()).toBeNull()
})
