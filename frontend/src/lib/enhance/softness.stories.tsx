import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { measureBlur, SOFT_BLUR } from './softness'

async function upscaledPage(factor: number): Promise<HTMLImageElement> {
  const small = Object.assign(document.createElement('canvas'), { width: 600, height: 900 })
  const ctx = small.getContext('2d')!
  ctx.fillStyle = '#fff'
  ctx.fillRect(0, 0, 600, 900)
  ctx.fillStyle = '#111'
  for (let y = 0; y < 900; y += 30) {
    for (let x = (y / 30) % 2 ? 0 : 15; x < 600; x += 30) ctx.fillRect(x, y, 3, 27)
  }
  const big = Object.assign(document.createElement('canvas'), { width: 600 * factor, height: 900 * factor })
  const scaled = big.getContext('2d')!
  scaled.imageSmoothingQuality = 'high'
  scaled.drawImage(small, 0, 0, big.width, big.height)
  const image = new Image()
  image.src = big.toDataURL('image/png')
  await image.decode()
  return image
}

const meta: Meta = { title: 'Lib/Enhance/Softness', render: () => <div /> }
export default meta

export const JudgedAtTheShownSize: StoryObj = {
  play: async () => {
    const [crisp, doubled] = await Promise.all([upscaledPage(1), upscaledPage(2)])
    await expect(measureBlur(crisp)).toBeLessThan(SOFT_BLUR)
    await expect(measureBlur(doubled)).toBeGreaterThan(SOFT_BLUR)
    await expect(measureBlur(doubled, 0.25)).toBeLessThan(SOFT_BLUR)
    await expect(measureBlur(doubled, 1.5)).toBe(measureBlur(doubled))
  },
}
