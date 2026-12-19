import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { librarySeries } from '../../../.storybook/mocks/library'
import { calledWith, clickRole, noText, seeRoles, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { SeriesRow } from './SeriesRow'

const byId = (id: number) => librarySeries.find((s) => s.id === id) ?? librarySeries[0]
const row = (id: number, play?: Story['play']): Story => ({ args: { series: byId(id) }, ...(play && { play }) })

const meta = {
  component: SeriesRow, tags: ['ai-generated'], parameters: { layout: 'padded' },
  args: { series: byId(1), selectMode: false, selected: false, readTracking: true, density: 'default', onToggle: fn() },
} satisfies Meta<typeof SeriesRow>

export default meta
type Story = StoryObj<typeof meta>

export const BehindAndQueued: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link')).toHaveAttribute('href', '/series/1'))
    await seeText(canvas, '140/142', 'Queued 2')
  },
}
export const NewChapters: Story = {
  args: { series: { ...byId(1), newChapterCount: 2 } },
  play: async ({ canvas }) => { await expect((await seeText(canvas, '2 new')).closest('[data-tip]')).toHaveAttribute('data-tip', '2 new chapters to read') },
}
export const NothingNew: Story = {
  args: { series: { ...byId(1), newChapterCount: 0 } },
  play: async ({ canvas }) => { await seeText(canvas, '140/142'); await noText(canvas, /new$/) },
}
export const Completed: Story = row(10, textPlay('48/48', 'Read'))
export const Downloading: Story = row(3, textPlay('Downloading 3'))
export const MutedAndUnmonitored: Story = {
  args: { series: { ...byId(6), monitored: false } },
  play: async ({ canvas }) => seeRoles(canvas, 'img', 'Notifications muted', 'Not monitored'),
}
export const NeverRead: Story = row(8)
export const NoReadTracking: Story = {
  args: { readTracking: false },
  play: async ({ canvasElement }) => { await expect(canvasElement.querySelector('.cover-ring')).toBeNull() },
}
export const ImportWithoutMetadata: Story = row(13, textPlay('9/9'))
export const LongTitle: Story = row(14)
export const Compact: Story = { args: { density: 'compact' } }
export const Comfortable: Story = { args: { density: 'comfortable' } }
export const SelectMode: Story = {
  args: { selectMode: true },
  play: async ({ args, canvas, userEvent }) => { await clickRole(canvas, userEvent, 'link'); await calledWith(args.onToggle, 1, false) },
}
export const Selected: Story = { args: { selectMode: true, selected: true } }
export const SavedOffline: Story = { args: { offline: 'saved' }, play: textPlay('Saved on this device') }
export const UnavailableOffline: Story = {
  args: { offline: 'unavailable' },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Not available offline')
    await waitFor(() => expect(canvas.getByRole('link')).toHaveAttribute('data-offline', 'unavailable'))
  },
}
