import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { afterPicks, seriesMsw } from '../../../.storybook/mocks/series'
import { AfterThisPanel } from './AfterThisPanel'

const meta = {
  component: AfterThisPanel,
  tags: ['ai-generated'],
  args: { picks: afterPicks().picks, onArchive: fn(), onDismiss: fn() },
  parameters: { layout: 'padded', msw: seriesMsw() },
} satisfies Meta<typeof AfterThisPanel>

export default meta
type Story = StoryObj<typeof meta>

export const Three: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByText(/^Side story/)).toBeVisible()
    await expect(canvas.getByText(/^Same author/)).toBeVisible()
    await expect(canvas.getByText(/^Closest in feel/)).toBeVisible()
    await expect(await canvas.findAllByRole('button', { name: /^Add / })).toHaveLength(2)
    await expect(canvas.getByRole('link', { name: /^Read / })).toHaveAttribute('href', '/read/1390')
    await userEvent.click(canvas.getByRole('button', { name: 'Archive' }))
    await expect(args.onArchive).toHaveBeenCalledOnce()
    await userEvent.click(canvas.getByRole('button', { name: 'Not now' }))
    await expect(args.onDismiss).toHaveBeenCalledOnce()
  },
}

/** Yours, with nothing on disk to read: it opens the series. */
export const OneOwned: Story = {
  args: { picks: [{ ...afterPicks().picks[1], chapterId: null }], onArchive: undefined },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /^Open / })).toHaveAttribute('href', '/series/1')
    await expect(canvas.queryByRole('button', { name: 'Archive' })).toBeNull()
  },
}
