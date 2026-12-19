import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getHang, getJson } from '../../../.storybook/mocks/api'
import { discoverPage, tasteProfileEmpty } from '../../../.storybook/mocks/discover'
import { DiscoverTasteStrip } from './DiscoverTasteStrip'

const meta = {
  component: DiscoverTasteStrip, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof DiscoverTasteStrip>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvas.getAllByText(/%$/).length).toBeGreaterThan(0))
    await expect(canvasElement.querySelector('.discover-taste-chip')?.getAttribute('data-tip')).toMatch(/^\d+% of your series carry .+/)
    await expect(canvas.getAllByText(/% of your series carry /).length).toBeGreaterThan(0)
  },
}
export const Loading: Story = { parameters: { msw: discoverPage(getHang('/recommendations/taste-profile')) } }
export const NoTagsYet: Story = {
  parameters: { msw: discoverPage(getJson('/recommendations/taste-profile', tasteProfileEmpty)) },
  play: async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelector('.discover-taste-strip')).toBeNull()) },
}
