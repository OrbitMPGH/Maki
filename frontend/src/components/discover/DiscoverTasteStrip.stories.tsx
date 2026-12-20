import { mswStory, expect, qNone, seeAll, type Meta, type StoryObj } from '@sb/storyHelpers'
import { getHang, getJson } from '@sb/mocks/api'
import { discoverPage, tasteProfileEmpty } from '@sb/mocks/discover'
import { DiscoverTasteStrip } from './DiscoverTasteStrip'

const meta = { component: DiscoverTasteStrip, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() } } satisfies Meta<typeof DiscoverTasteStrip>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await seeAll(canvas, /%$/)
    await expect(canvasElement.querySelector('.discover-taste-chip')?.getAttribute('data-tip')).toMatch(/^\d+% of your series carry .+/)
    await expect(canvas.getAllByText(/% of your series carry /).length).toBeGreaterThan(0)
  },
}
export const Loading = mswStory(discoverPage(getHang('/recommendations/taste-profile')))
export const NoTagsYet: Story = {
  parameters: { msw: discoverPage(getJson('/recommendations/taste-profile', tasteProfileEmpty)) },
  play: async ({ canvasElement }) => { await qNone(canvasElement, '.discover-taste-strip') },
}
