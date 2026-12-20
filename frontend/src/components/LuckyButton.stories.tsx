import { cover } from '@sb/mocks/api'
import { seedTitles } from '@sb/mocks/discover'
import { called, clickBtn, expect, fn, rolePlay, seeRole, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { LuckyButton } from './LuckyButton'

const candidates = seedTitles.slice(0, 8).map((s, i) => ({ key: String(30000 + i), title: s.title, coverUrl: cover(s.title) }))
const meta = { component: LuckyButton, tags: ['ai-generated'], args: { candidates, onPick: fn() }, parameters: { layout: 'centered' } } satisfies Meta<typeof LuckyButton>
export default meta
type Story = StoryObj<typeof meta>
export const Icon: Story = { play: rolePlay('button', 'Feeling lucky') }
export const RollsAndPicks: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Feeling lucky')
    await wf(() => expect(args.onPick).toHaveBeenCalledOnce(), { timeout: 6000 })
    await wf(() => expect(args.onPick).toHaveBeenCalledWith(expect.stringMatching(/^3000[0-7]$/)))
  },
}
export const NothingToRoll: Story = {
  args: { candidates: [] },
  play: async ({ args, canvas, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Nothing to roll' })
    await wf(() => expect(button).toHaveAttribute('aria-disabled', 'true'))
    await userEvent.click(button)
    await wf(() => expect(args.onPick).not.toHaveBeenCalled())
  },
}
export const Pill: Story = {
  args: { variant: 'pill', onDismiss: fn() },
  play: async ({ args, canvas, userEvent }) => {
    await seeRole(canvas, 'button', 'Roll again')
    await clickBtn(canvas, userEvent, 'Close')
    await called(args.onDismiss)
  },
}
export const OneCandidate: Story = {
  args: { candidates: candidates.slice(0, 1) },
  play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Feeling lucky'); await wf(() => expect(args.onPick).toHaveBeenCalledWith('30000'), { timeout: 6000 }) },
}
