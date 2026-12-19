import '../../styles/reader.css'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import ServerEnhanceStatus from './ServerEnhanceStatus'

const meta = {
  component: ServerEnhanceStatus,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { phase: 'loading', method: 'server:realesrgan-av3', style: 'detailed', chrome: false, rtl: false },
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof ServerEnhanceStatus>

export default meta
type Story = StoryObj<typeof meta>

export const Detailed: Story = {}

export const DetailedOnAPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile2' } },
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvasElement }) => {
    const text = canvasElement.querySelector<HTMLElement>('.reader-enhance-status > span')!
    await expect(text).toHaveTextContent('Loading the upscaled page')
    const range = document.createRange()
    range.selectNodeContents(text)
    await expect(new Set([...range.getClientRects()].map((r) => Math.round(r.bottom))).size).toBe(1)
  },
}
