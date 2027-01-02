import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { finishedEnding } from '../../../.storybook/mocks/series'
import { Panel } from '../ui/Panel'
import { FinishedFigures, ReadingSpans } from './FinishedPanel'
import './ReadMove'

/** The figures and dates of a finished series, as its Progress panel has them. */
const meta = {
  component: FinishedFigures,
  tags: ['ai-generated'],
  args: { ending: finishedEnding },
  render: (args) => (
    <Panel w={360}>
      <FinishedFigures {...args} />
      <ReadingSpans {...args} />
    </Panel>
  ),
} satisfies Meta<typeof FinishedFigures>

export default meta
type Story = StoryObj<typeof meta>

export const Known: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('in 15 sittings')).toBeVisible()
    await expect(canvas.getByText('20 days')).toBeVisible()
  },
}

export const DatesOnly: Story = { args: { ending: { ...finishedEnding, seconds: null, sittings: null } } }

export const ReadTwice: Story = {
  args: { ending: { ...finishedEnding, first: { startedAt: '2025-03-02T18:00:00Z', finishedAt: '2025-04-11T21:00:00Z' } } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/^First read /)).toBeVisible()
  },
}

/** Read elsewhere or marked by hand: there is nothing true to say. */
export const NothingKnown: Story = {
  args: { ending: { ...finishedEnding, last: null, seconds: null, sittings: null } },
  play: async ({ canvas }) => {
    await expect(canvas.queryByText(/sitting|start to end|Started/)).toBeNull()
  },
}
