import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, expect, it, vi } from 'vitest'
import { BACKGROUNDS } from './prefs'
import { edgeOf, useReaderGround, type ReaderGround } from './useEdgeBackground'

const picture = async (colour: string) => {
  const image = new Image()
  image.src = `data:image/svg+xml,${encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="80" height="120"><rect width="80" height="120" fill="${colour}"/></svg>`)}`
  await image.decode()
  return image
}

let ground: ReaderGround

function Probe({ urls, page }: { urls: string[]; page: number }) {
  ground = useReaderGround(BACKGROUNDS.auto, urls, page, page, false)
  return null
}

afterEach(() => {
  vi.restoreAllMocks()
  sessionStorage.clear()
})

it('takes the colour of a page read ahead on the turn, without reading it again', async () => {
  const urls = ['/edge-test/0', '/edge-test/1']
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<Probe urls={urls} page={0} />))
  const first = await picture('#ff0000')
  await act(async () => ground.note(0, first))
  expect(ground.background).toBe('rgb(255, 0, 0)')

  const second = await picture('#0000ff')
  edgeOf(urls[1], second)
  expect(ground.background).toBe('rgb(255, 0, 0)')

  const read = vi.spyOn(CanvasRenderingContext2D.prototype, 'getImageData')
  await act(async () => root.render(<Probe urls={urls} page={1} />))
  await act(async () => ground.note(1, second))
  expect(ground.background).toBe('rgb(0, 0, 255)')
  expect(read).not.toHaveBeenCalled()
  await act(async () => root.unmount())
})
