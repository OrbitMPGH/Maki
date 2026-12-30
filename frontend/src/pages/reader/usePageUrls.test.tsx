import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it, vi } from 'vitest'

vi.mock('./pageBlobs', () => ({
  holdPage: () => Promise.resolve(null),
  pinPage: () => () => {},
  retainHeldPages: () => () => {},
}))

import { usePreload } from './usePageUrls'

const page = (colour: string) =>
  `data:image/svg+xml,${encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="8" height="12"><rect width="8" height="12" fill="${colour}"/></svg>`)}`
const urls = ['red', 'green', 'blue', 'white'].map(page)

function Probe({ pages, onIdle }: { pages: number[]; onIdle: (index: number, image: HTMLImageElement) => void }) {
  usePreload(urls, pages, undefined, onIdle)
  return null
}

it('hands over each decoded page once, and none that left the window first', async () => {
  const seen = vi.fn((index: number, image: HTMLImageElement) => (image.src === urls[index] ? index : -1))
  const root = createRoot(document.createElement('div'))
  const early = [0, 1]
  const later = [1, 2]
  await act(async () => root.render(<Probe pages={early} onIdle={seen} />))
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)))
  expect(seen).not.toHaveBeenCalled()
  await act(async () => root.render(<Probe pages={later} onIdle={seen} />))
  await vi.waitFor(() => expect(seen).toHaveBeenCalledTimes(2), { timeout: 3000 })
  await new Promise((resolve) => setTimeout(resolve, 400))
  expect(seen.mock.results.map((result) => result.value as number).sort()).toEqual([1, 2])
  await act(async () => root.unmount())
})
