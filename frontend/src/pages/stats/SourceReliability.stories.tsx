import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { sourceReliability, sourceUsage } from '../../../.storybook/mocks/insights'
import { Panel } from '../../components/ui/Panel'
import { SourceReliability } from './SourceReliability'

const meta = {
  component: SourceReliability,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <Panel p="md">
        <Story />
      </Panel>
    ),
  ],
  args: { sources: sourceUsage, reliability: sourceReliability },
} satisfies Meta<typeof SourceReliability>

export default meta
type Story = StoryObj<typeof meta>

/** Asura Scans sits under 80% success, so its rate is drawn in the warning colour. The two queue
 * columns name their 30 day window in the header. */
export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('columnheader', { name: /^Success ?30 days$/ })).toBeVisible()
    await expect(await canvas.findByRole('columnheader', { name: /^Median wait ?30 days$/ })).toBeVisible()
    await expect(await canvas.findByText('MangaDex')).toBeVisible()
    await expect(await canvas.findByText('Torrent')).toBeVisible()
  },
}

/** The server sends a source's key, and the table shows its name. */
export const NamesForKeys: Story = {
  args: { sources: [{ ...sourceUsage[0], name: 'mangadex' }], reliability: [] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('MangaDex')).toBeVisible()
  },
}

/** Sources on disk with no download in the last 30 days have nothing to rate, so those columns go. */
export const NoRecentDownloads: Story = {
  args: { reliability: [] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('MangaDex')).toBeVisible()
    await expect(canvas.queryByRole('columnheader', { name: /^Success ?30 days$/ })).toBeNull()
    await expect(canvas.queryByRole('columnheader', { name: /^Median wait ?30 days$/ })).toBeNull()
  },
}

export const NothingDownloaded: Story = {
  args: { sources: [], reliability: [] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing downloaded yet.')).toBeVisible()
  },
}
