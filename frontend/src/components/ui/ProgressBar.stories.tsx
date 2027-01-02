import type { Meta, StoryObj } from '@storybook/react-vite'
import { Stack, Text } from '@mantine/core'
import { expect } from 'storybook/test'
import { ProgressBar } from './ProgressBar'

const meta = {
  component: ProgressBar,
  tags: ['ai-generated'],
  args: { kind: 'read', value: 25, max: 64, label: 'Reading progress' },
  decorators: [
    (Story) => (
      <div style={{ width: 320 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ProgressBar>

export default meta
type Story = StoryObj<typeof meta>

/** The fill is the printed number over the total, whatever the other bars around it say. */
export const Read: Story = {
  play: async ({ canvas }) => {
    const bar = await canvas.findByRole('progressbar', { name: 'Reading progress' })
    await expect(bar).toHaveAttribute('aria-valuenow', '25')
    await expect(bar.querySelector<HTMLElement>('.progress-bar-fill')?.style.width).toBe('39.0625%')
  },
}

export const EveryKind: Story = {
  render: () => (
    <Stack gap="md">
      {(['read', 'disk', 'waiting', 'working', 'share'] as const).map((kind) => (
        <Stack key={kind} gap={4}>
          <Text size="sm">{kind}, 43%</Text>
          <ProgressBar kind={kind} value={43} />
        </Stack>
      ))}
    </Stack>
  ),
}

/** Green is on disk, amber after it is wanted and not here yet, the bare track is not wanted. */
export const OnDiskAndWaiting: Story = {
  args: { kind: 'disk', value: 59, max: 72, rest: 8, label: 'Download progress' },
}

/** With "Series cards" set to show reading on the bar: read, then on disk and unread. */
export const ReadAndOnDisk: Story = {
  args: { kind: 'read', value: 25, max: 72, rest: 34 },
}

export const Empty: Story = {
  args: { value: 0 },
}

/** Nothing is counted yet, so the bar sweeps and reports no value. */
export const Sweeping: Story = {
  args: { kind: 'working', value: null, label: 'Counting files' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('progressbar', { name: 'Counting files' })).not.toHaveAttribute('aria-valuenow')
  },
}

export const Failed: Story = {
  args: { kind: 'working', value: 60, max: 100, tone: 'danger', moving: false, label: 'Download progress' },
}
