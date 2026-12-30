import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { cover } from '../../../.storybook/mocks/api'
import { seriesById } from '../../../.storybook/mocks/shared'
import { StatsCover, type StatsCoverProps } from './StatsCover'

/** A story sets one target or the other, which its args cannot say as a union. */
type Args = Omit<StatsCoverProps, 'to' | 'onClick' | 'onPress'> & { to?: string; onPress?: () => void }

const meta = {
  component: StatsCover as ComponentType<Args>,
  tags: ['ai-generated'],
  parameters: { layout: 'centered' },
  decorators: [
    (Story) => (
      <div style={{ width: 160 }}>
        <Story />
      </div>
    ),
  ],
  args: { seriesId: 3, title: seriesById(3).title, coverUrl: cover(3), to: '/series/3' },
} satisfies Meta<Args>

export default meta
type Story = StoryObj<typeof meta>

export const Title: Story = {
  args: { small: 'Since 3 Nov' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: new RegExp(seriesById(3).title) })).toHaveAttribute('href', '/series/3')
  },
}

/** A figure leads, and the title is still what a screen reader hears first. */
export const Figure: Story = {
  args: { big: '1h 40m', small: '17 ch. left', bar: { value: 40, max: 57 } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: new RegExp(`^${seriesById(3).title}.*1h 40m`) })).toBeVisible()
  },
}

export const Ranked: Story = {
  args: { rank: 1, small: '33 ch.', corner: <span className="cover-badge">3h 7m</span> },
}

/** Chapters at one end of the foot and time at the other. */
export const TwoFigures: Story = {
  args: { rank: 2, small: '30 ch.', end: '2h 54m' },
}

/** What a press does, for a cover whose foot names neither the series nor that. */
export const WithATip: Story = {
  args: { big: '1h 40m', small: '17 ch. left', tip: `Read ${seriesById(3).title}` },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link')).toHaveAttribute('data-tip', `Read ${seriesById(3).title}`)
  },
}

/** Twice the width: the figure is larger, the rest keeps its size. */
export const Large: Story = {
  args: { big: '1h 40m', small: '17 ch. left', bar: { value: 40, max: 57 }, rank: 1, sizes: '320px' },
  decorators: [
    (Story) => (
      <div style={{ width: 320 }}>
        <Story />
      </div>
    ),
  ],
}

export const Pressed: Story = {
  args: { to: undefined, onPress: fn(), big: '1h 40m' },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: new RegExp(seriesById(3).title) }))
    await expect(args.onPress).toHaveBeenCalledOnce()
  },
}

/** A series that has left the library: no cover, and nowhere to go. */
export const WithoutACover: Story = {
  args: { seriesId: null, coverUrl: null, to: undefined, small: '4 ch.', rank: 12 },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('link')).toBeNull()
    await expect(canvas.queryByRole('button')).toBeNull()
  },
}
