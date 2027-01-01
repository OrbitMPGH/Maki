import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
vi.mock('../../lib/a11yPrefs', async (original) => ({ ...(await original<object>()), reduceMotion: () => false }))

import { HeldPage, takePicture, useHeldPicture } from './heldPicture'

const PIXEL =
  'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="40" height="60"><rect width="40" height="60" fill="red"/></svg>')

let host: HTMLDivElement
let root: ReturnType<typeof createRoot>
let reader: ReturnType<typeof useHeldPicture>

function Reader({ chapterId }: { chapterId: number }) {
  reader = useHeldPicture(chapterId)
  return <div className="reader-root">{reader.held && <HeldPage picture={reader.held} />}</div>
}

const show = (chapterId: number) => act(async () => root.render(<Reader chapterId={chapterId} />))
const held = () => host.querySelector('.reader-held')
const next = { chapterId: 2, label: 'Ch. 2', back: false, seriesTitle: 'Lanterns', coverUrl: null }

/** A reader root with one page on screen, as the chapter being left has it. */
async function pageOnScreen() {
  const page = document.createElement('div')
  page.className = 'reader-root'
  page.innerHTML = `<div class="reader-surface" style="position:absolute;inset:0;overflow:auto"><div class="reader-paged" style="translate: 80px 0; opacity: 0.6"><img id="a" class="reader-page" data-page="17" data-reveal="true" alt="Page 18" src="${PIXEL}" style="width:900px;height:3000px"><img class="reader-page" alt="" src="${PIXEL}" style="display:none"><div class="reader-leaf" data-beside="left"><img alt="" src="${PIXEL}"></div></div></div>`
  document.body.append(page)
  await Promise.all([...page.querySelectorAll('img')].map((image) => image.decode()))
  return page
}

beforeEach(() => {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  document.body.replaceChildren()
})

it('copies the pixels and none of the page it came from', async () => {
  const page = await pageOnScreen()
  const copy = takePicture(page.querySelector('.reader-surface')!)
  expect(copy.querySelectorAll('img')).toHaveLength(0)
  const canvases = copy.querySelectorAll('canvas')
  expect(canvases).toHaveLength(1)
  // As large as the page is drawn, or as the page is.
  expect([canvases[0].width, canvases[0].height, canvases[0].style.width]).toEqual([40, 60, '900px'])
  expect([...canvases[0].getContext('2d')!.getImageData(20, 30, 1, 1).data]).toEqual([255, 0, 0, 255])
  expect(canvases[0].className).toBe('reader-page')
  expect(copy.querySelector('[data-page], [data-reveal], [id]')).toBeNull()
  const paged = copy.querySelector<HTMLElement>('.reader-paged')!
  // It goes on from where a finger left it, and takes no neighbour along.
  expect([paged.style.translate, paged.style.opacity]).toEqual(['80px', ''])
  expect(copy.querySelector('[data-beside]')).toBeNull()
})

it('copies only what a strip has on screen, each part where it was', async () => {
  const page = document.createElement('div')
  page.className = 'reader-root'
  const image = (loaded: boolean) =>
    `<img class="reader-page" ${loaded ? 'data-loaded' : ''} alt="" src="${PIXEL}" style="display:block;width:400px;height:600px">`
  page.innerHTML = `<div class="reader-surface" style="position:absolute;top:0;left:0;width:500px;height:700px;overflow:auto"><div class="reader-continuous" style="display:block">${image(true).repeat(3)}${image(false)}</div></div>`
  document.body.append(page)
  const surface = page.querySelector<HTMLElement>('.reader-surface')!
  await Promise.all([...page.querySelectorAll('img')].map((img) => img.decode()))
  surface.scrollTop = 1000
  const parts = [...takePicture(surface).children] as HTMLCanvasElement[]
  // The third page ends at 800, where the unloaded fourth begins.
  const dpr = devicePixelRatio
  expect(parts.map((part) => [part.width / dpr, part.height / dpr])).toEqual([[400, 200], [400, 500]])
  expect(parts.map((part) => part.style.top)).toEqual(['0px', '200px'])
  expect(parts.every((part) => part.style.width === '400px')).toBe(true)
})

it('copies the heading between two chapters, and a page cut at its top from there on', async () => {
  const page = document.createElement('div')
  page.className = 'reader-root'
  const image = (style: string) =>
    `<img class="reader-page" data-loaded alt="" src="${PIXEL}" style="display:block;width:400px;height:600px;${style}">`
  page.innerHTML = `<div class="reader-surface" style="position:absolute;top:0;left:0;width:500px;height:700px;overflow:auto"><div class="reader-continuous" style="display:block;width:400px">${image('')}<div class="reader-divider" style="width:300px;height:100px;min-height:0;border:0;padding:0">Ch. 2</div><div data-cut="true" style="display:flow-root;height:500px;overflow:clip">${image('margin-top:-100px')}</div></div></div>`
  document.body.append(page)
  const surface = page.querySelector<HTMLElement>('.reader-surface')!
  await Promise.all([...page.querySelectorAll('img')].map((img) => img.decode()))
  surface.scrollTop = 200
  const parts = [...takePicture(surface).children] as HTMLElement[]
  expect(parts.map((part) => [part.tagName, part.style.top, part.style.left])).toEqual([
    ['CANVAS', '0px', '0px'],
    ['CANVAS', '500px', '0px'],
    ['DIV', '400px', '0px'],
  ])
  expect([parts[2].textContent, parts[2].style.width]).toEqual(['Ch. 2', '300px'])
})

it('shows the picture for the chapter being opened and no other, where it was scrolled to', async () => {
  const page = await pageOnScreen()
  page.querySelector('.reader-surface')!.scrollTop = 500
  await show(1)
  await act(async () => reader.hold(2, page))
  expect(held()).toBeNull()
  await show(2)
  expect(held()?.hasAttribute('inert')).toBe(true)
  expect(host.querySelector('.reader-surface')?.scrollTop).toBe(500)
  await show(3)
  expect(held()).toBeNull()
  await show(2)
  expect(held()).toBeNull()
})

it('has a chapter opening from the moment it is asked for until its page can be drawn', async () => {
  const page = await pageOnScreen()
  await show(1)
  await act(async () => reader.open(next))
  // A page turned in the chapter being left, while its last write is still going out.
  await act(async () => reader.release())
  expect(reader.opening).toEqual(next)
  await act(async () => reader.hold(2, page))
  await show(2)
  expect([held() !== null, reader.opening]).toEqual([true, next])
  await act(async () => reader.release())
  expect(reader.opening).toBeNull()
  // The picture steps out of the way first.
  expect(held()?.getAnimations()).toHaveLength(1)
  await vi.waitFor(() => expect(held()).toBeNull(), 1000)
})

it.each([
  [false, 1, '-24px', '24px'],
  [true, 1, '24px', '-24px'],
  [false, -1, '24px', '-24px'],
] as const)('steps to the side the reading comes from (back %s, toward %s)', async (back, toward, gone, comes) => {
  const page = await pageOnScreen()
  const picture = { chapterId: 2, copy: takePicture(page.querySelector('.reader-surface')!), scroll: { top: 0, left: 0 }, ground: '#000', back }
  const draw = (leaving: boolean) =>
    act(async () =>
      root.render(
        <div className="reader-root">
          <div className="reader-surface" id="new" />
          <HeldPage picture={{ ...picture, leaving }} toward={toward} />
        </div>,
      ),
    )
  await draw(false)
  expect(picture.copy.getAnimations()).toEqual([])
  await draw(true)
  const frames = (el: Element) => el.getAnimations().map((a) => (a.effect as KeyframeEffect).getKeyframes().map((k) => String(k.translate).split(' ')[0]))
  expect(frames(picture.copy)).toEqual([['0px', gone]])
  expect(frames(host.querySelector('#new')!)).toEqual([[comes, '0px']])
})

it('forgets the chapter that was opening when another one opens', async () => {
  await show(1)
  await act(async () => reader.open(next))
  await show(3)
  expect(reader.opening).toBeNull()
})

it('has nothing to hold when no page was up', async () => {
  await show(1)
  await act(async () => reader.hold(2, host.querySelector<HTMLElement>('.reader-root')))
  await show(2)
  expect(held()).toBeNull()
})
