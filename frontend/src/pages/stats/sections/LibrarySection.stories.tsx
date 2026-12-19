import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import '@mantine/charts/styles.css'
import { getFail, getHang, getJson } from '../../../../.storybook/mocks/api'
import { libraryFor, libraryGrowthHandler, libraryHandler, sectionProps } from '../../../../.storybook/mocks/insights'
import { noText, seeRole, seeText, textPlay } from '../../../../.storybook/storyHelpers'
import LibrarySection from './LibrarySection'

const lib = (patch: Partial<ReturnType<typeof libraryFor>>, play: Story['play']): Story => ({
  parameters: { msw: [getJson('/stats/library', () => ({ ...libraryFor('rich'), ...patch }))] },
  play,
})

const meta = {
  component: LibrarySection, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <div className="stats-layout"><Story /></div>], args: sectionProps,
} satisfies Meta<typeof LibrarySection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('Growth', 'Composition', 'Biggest on disk', 'Genres in the library', /delivered/) }
export const ReaderRequests = lib({ requests: { allUsers: false, open: 1, resolved90d: 2, medianResolveHours: null } }, textPlay('Your requests'))
export const EmptyLibrary: Story = {
  parameters: { msw: [libraryHandler('empty'), libraryGrowthHandler('empty')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing in the library yet.', { exact: false })).toBeVisible()
    await seeText(canvas, 'Disk used')
    await noText(canvas, 'Growth')
  },
}
export const TwelveMonths: Story = {
  args: { range: { from: '2025-10-20', to: '2026-10-19' }, previous: { from: '2024-10-20', to: '2025-10-19' }, preset: '12m', windowLabel: 'the last 12 months' },
}
export const Loading: Story = { parameters: { msw: [getHang('/stats/library')] } }
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/stats/library', 500)] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load library stats"); await seeRole(canvas, 'button', 'Retry') },
}
export const GrowthFailed: Story = {
  parameters: { msw: [getFail('/stats/library/growth', 500)] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load library growth"); await noText(canvas, 'Nothing to show yet.') },
}
export const CompositionWithoutData = lib(
  { byStatus: [], byType: [], byContentRating: [] },
  async ({ canvas }) => { await seeText(canvas, 'No status, type or rating data yet.'); await noText(canvas, 'By status') },
)
export const NoRequestsResolved = lib(
  { requests: { allUsers: true, open: 0, resolved90d: 0, medianResolveHours: null } },
  async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'Requests and monitoring')
    await expect((await canvas.findByText('All requests')).closest('.figure-strip-item')).toHaveAttribute('data-zero', 'true')
  },
)
