import { expect, qCount, type Meta, type StoryObj } from '@sb/storyHelpers'
import { RailSkeleton } from './RailSkeleton'

const meta = { component: RailSkeleton, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof RailSkeleton>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = { play: async ({ canvasElement }) => { await qCount(canvasElement, '.discover-rail-item', 12) } }
export const WithTitle: Story = {
  args: { title: true },
  play: async ({ canvasElement }) => {
    await qCount(canvasElement, '.section-header-lead .mantine-Skeleton-root', 2)
    await expect(canvasElement.querySelector('.section-header .section-header-rule')).not.toBeNull()
  },
}
export const Engine: Story = { args: { engine: true, count: 8, title: true, titleWidth: 240 } }
export const FewCards: Story = { args: { count: 3 }, play: async ({ canvasElement }) => { await qCount(canvasElement, '.discover-rail-item', 3) } }
