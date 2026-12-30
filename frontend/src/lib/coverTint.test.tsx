import { flushSync } from 'react-dom'
import { createRoot } from 'react-dom/client'
import { expect, it } from 'vitest'
import { sampleShownCover, useSampledCover } from './coverTint'

function Probe({ cover }: { cover: string }) {
  const sampled = useSampledCover(cover)
  drawn.push(sampled ? `${sampled.tint} ${sampled.late}` : 'none')
  return null
}
let drawn: string[] = []
function firstDraw(cover: string) {
  drawn = []
  const root = createRoot(document.createElement('div'))
  flushSync(() => root.render(<Probe cover={cover} />))
  root.unmount()
  return drawn[0]
}

async function shown(src: string) {
  const canvas = Object.assign(document.createElement('canvas'), { width: 24, height: 36 })
  const ctx = canvas.getContext('2d')!
  ctx.fillStyle = 'rgb(200, 60, 40)'
  ctx.fillRect(0, 0, 24, 36)
  const img = new Image()
  img.src = canvas.toDataURL()
  await img.decode()
  Object.defineProperty(img, 'currentSrc', { value: src })
  return img
}

it('knows the colour of a pressed cover on the first draw of the page it opens', async () => {
  const cover = '/api/v1/mediacover/7/cover.jpg?v=1#blur'
  expect(firstDraw(cover)).toBe('none')
  // The card shows the small file, by its full address.
  sampleShownCover(await shown(`${window.location.origin}/api/v1/mediacover/7/cover-sm.jpg?v=1#blur`))
  expect(firstDraw(cover)).toMatch(/^#[0-9a-f]{6} false$/)
  expect(firstDraw('/api/v1/mediacover/8/cover.jpg?v=1')).toBe('none')
})

it('leaves a cover that has not loaded to be sampled later', () => {
  const img = new Image()
  img.src = '/api/v1/mediacover/9/cover-sm.jpg'
  sampleShownCover(img)
  expect(firstDraw('/api/v1/mediacover/9/cover.jpg')).toBe('none')
})
