import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, beforeEach, expect, it } from 'vitest'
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
  page.innerHTML = `<div class="reader-surface" style="position:absolute;inset:0;overflow:auto"><div class="reader-paged" style="translate: 80px 0; opacity: 0.6"><img id="a" class="reader-page" data-page="17" data-reveal="true" alt="Page 18" src="${PIXEL}" style="width:900px;height:3000px"><img class="reader-page" alt="" src="${PIXEL}" style="display:none"></div></div>`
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
  expect([...canvases[0].getContext('2d')!.getImageData(20, 30, 1, 1).data]).toEqual([255, 0, 0, 255])
  expect(canvases[0].className).toBe('reader-page')
  expect(copy.querySelector('[data-page], [data-reveal], [id]')).toBeNull()
  const paged = copy.querySelector<HTMLElement>('.reader-paged')!
  expect([paged.style.translate, paged.style.opacity]).toEqual(['', ''])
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
  expect([held(), reader.opening]).toEqual([null, null])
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
