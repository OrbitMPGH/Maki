import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { cover } from '../../.storybook/mocks/api'
import { seedTitles } from '../../.storybook/mocks/discover'
import { clickBtn, rolePlay, seeRole } from '../../.storybook/storyHelpers'
import { LuckyButton } from './LuckyButton'

const candidates = seedTitles.slice(0, 8).map((s, i) => ({ key: String(30000 + i), title: s.title, coverUrl: cover(s.title) }))
const meta = { component: LuckyButton, tags: ['ai-generated'], args: { candidates, onPick: fn() }, parameters: { layout: 'centered' } } satisfies Meta<typeof LuckyButton>
export default meta
type Story = StoryObj<typeof meta>

export const Icon: Story = { play: rolePlay('button', 'Feeling lucky') }
export const RollsAndPicks: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Feeling lucky')
    await waitFor(() => expect(args.onPick).toHaveBeenCalledOnce(), { timeout: 6000 })
    await waitFor(() => expect(args.onPick).toHaveBeenCalledWith(expect.stringMatching(/^3000[0-7]$/)))
  },
}
export const NothingToRoll: Story = {
  args: { candidates: [] },
  play: async ({ args, canvas, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Nothing to roll' })
    await waitFor(() => expect(button).toHaveAttribute('aria-disabled', 'true'))
    await userEvent.click(button)
    await waitFor(() => expect(args.onPick).not.toHaveBeenCalled())
  },
}
export const Pill: Story = {
  args: { variant: 'pill', onDismiss: fn() },
  play: async ({ args, canvas, userEvent }) => {
    await seeRole(canvas, 'button', 'Roll again')
    await clickBtn(canvas, userEvent, 'Close')
    await waitFor(() => expect(args.onDismiss).toHaveBeenCalled())
  },
}
export const OneCandidate: Story = {
  args: { candidates: candidates.slice(0, 1) },
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Feeling lucky')
    await waitFor(() => expect(args.onPick).toHaveBeenCalledWith('30000'), { timeout: 6000 })
  },
}
