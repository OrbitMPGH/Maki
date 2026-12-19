import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import { calledTimes, clickBtn, seeText } from '../../../.storybook/storyHelpers'
import { ArchiveHint } from './ArchiveHint'

const meta = { component: ArchiveHint, tags: ['ai-generated'], args: { onArchive: fn(), onDismiss: fn() } } satisfies Meta<typeof ArchiveHint>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => { await seeText(canvas, "You've finished this. Archive it?"); await clickBtn(canvas, userEvent, 'Archive'); await calledTimes(args.onArchive, 1) },
}
export const Dismiss: Story = { play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Dismiss'); await calledTimes(args.onDismiss, 1) } }
