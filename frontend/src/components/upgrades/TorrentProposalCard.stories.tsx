import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { failApi, postJson } from '../../../.storybook/mocks/api'
import { seriesMsw, torrentProposal } from '../../../.storybook/mocks/series'
import { bodyOf, clickBtn, isDisabled, isEnabled, noRole, seeText } from '../../../.storybook/storyHelpers'
import { TorrentProposalCard } from './TorrentProposalCard'

const meta = { component: TorrentProposalCard, tags: ['ai-generated'], args: { proposal: torrentProposal(1) }, parameters: { msw: seriesMsw() } } satisfies Meta<typeof TorrentProposalCard>
export default meta
type Story = StoryObj<typeof meta>

export const Panel: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link', { name: 'Lanterns Over Kasumi' })).toHaveAttribute('href', '/series/1?tab=chapters'))
    await isEnabled(canvas, 'button', 'Grab')
  },
}
export const Banner: Story = { args: { banner: true }, play: async ({ canvas }) => { await noRole(canvas, 'link', 'Lanterns Over Kasumi') } }
export const WithWarnings: Story = {
  args: {
    proposal: torrentProposal(3, {
      reasons: ['title_uncertain', 'whole_series_pack', 'over_budget'], tier: 'scanlator',
      span: { volumeStart: null, volumeEnd: null, chapters: [], wholeSeries: true }, sizeBytes: 6_400_000_000, missingCount: 12, unknownCount: 4,
    }),
  },
}
export const AlreadyDownloading: Story = {
  args: { proposal: torrentProposal(1, { queueItemId: 9100 }) },
  play: async ({ canvas }) => { await seeText(canvas, 'Already downloading'); await noRole(canvas, 'button', 'Grab') },
}
export const GrabSendsToClient: Story = {
  parameters: { msw: seriesMsw(postJson('/upgrades/proposals/:id/grab', { queueItemId: 9100 })) },
  play: async ({ canvas, canvasElement, userEvent }) => { await clickBtn(canvas, userEvent, 'Grab'); await seeText(bodyOf(canvasElement), /Sent to the download client/) },
}
const dismissStory = (status: number, message: string, disabled: boolean): Story => ({
  parameters: { msw: seriesMsw(failApi('post', '/upgrades/proposals/:id/dismiss', status, message)) },
  args: { proposal: torrentProposal(1) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Dismiss')
    await seeText(bodyOf(canvasElement), message)
    const check = disabled ? isDisabled : isEnabled
    await check(canvas, 'button', 'Dismiss')
    await check(canvas, 'button', 'Grab')
  },
})
export const DismissFails: Story = dismissStory(409, 'This proposal was already resolved', true)
export const DismissFailsBriefly: Story = dismissStory(503, 'The server is busy', false)
export const ReaderCannotDecide: Story = {
  parameters: { auth: 'reader', msw: seriesMsw() },
  play: async ({ canvas }) => { await seeText(canvas, /Northwind/); await noRole(canvas, 'button', 'Grab') },
}
