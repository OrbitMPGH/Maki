import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, neverResolve } from '../../../.storybook/mocks/api'
import { discoverPage, tasteProfileEmpty } from '../../../.storybook/mocks/discover'
import { DiscoverTasteStrip } from './DiscoverTasteStrip'

const meta = {
  component: DiscoverTasteStrip,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: discoverPage() },
  args: { view: 'read' },
} satisfies Meta<typeof DiscoverTasteStrip>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvas.getAllByText(/%$/).length).toBeGreaterThan(0))
    // The share says what it is a share of, on hover and to a screen reader.
    const chip = canvasElement.querySelector('.discover-taste-chip')
    await expect(chip?.getAttribute('data-tip')).toMatch(/^\d+% of your series carry .+/)
    await expect(canvas.getAllByText(/% of your series carry /).length).toBeGreaterThan(0)
  },
}

export const Loading: Story = {
  parameters: { msw: discoverPage(http.get(api('/recommendations/taste-profile'), () => neverResolve())) },
}

export const NoTagsYet: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/taste-profile'), () => HttpResponse.json(tasteProfileEmpty))),
  },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.discover-taste-strip')).toBeNull())
  },
}
