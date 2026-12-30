import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { Panel } from '../../components/ui/Panel'
import ReadingTimelineChart from './ReadingTimelineChart'

const data = [4, 0, 12, 7, 0, 3, 21].map((chapters, i) => ({
  key: `2026-12-1${i}`,
  bucket: `Dec 1${i}`,
  Chapters: chapters,
  Hours: chapters / 10,
}))

const meta = {
  component: ReadingTimelineChart,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <Panel p="md">
        <Story />
      </Panel>
    ),
  ],
  args: { data, bucketCount: data.length, metric: 'chapters', label: 'Chapters' },
} satisfies Meta<typeof ReadingTimelineChart>

export default meta
type Story = StoryObj<typeof meta>

export const Bars: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapters' })).toBeVisible()
    await expect(canvas.queryByRole('button')).toBeNull()
  },
}

/** A bar that can be pressed, and more in its tooltip than the figure. Both get the day's key. */
export const Pressable: Story = {
  args: { onPress: fn(), tip: (bucket) => <div>Two series on {bucket}</div> },
  play: async ({ args, canvas, userEvent }) => {
    const bar = await canvas.findByRole('button', { name: 'Dec 12: 12' })
    await userEvent.hover(bar)
    await expect(await canvas.findByText('Two series on 2026-12-12')).toBeVisible()
    await userEvent.click(bar)
    await expect(args.onPress).toHaveBeenCalledWith('2026-12-12')
  },
}
