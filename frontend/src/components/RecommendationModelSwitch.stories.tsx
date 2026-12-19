import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { failApi, postJson } from '../../.storybook/mocks/api'
import { discoverPage, indexStatusBuilding, indexStatusMissing, indexStatusOff, indexStatusReady } from '../../.storybook/mocks/discover'
import { bodyOf, calledWith, clickBtn, clickRole, isChecked, isDisabled, isEnabled, seeRole, seeText, textPlay, withMaxWidth, type Scope } from '../../.storybook/storyHelpers'
import { RecommendationModelSwitch } from './RecommendationModelSwitch'

const meta = {
  component: RecommendationModelSwitch, tags: ['ai-generated'], decorators: [withMaxWidth(520)],
  args: { status: indexStatusReady, onSelect: fn(), busy: false }, parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof RecommendationModelSwitch>
export default meta
type Story = StoryObj<typeof meta>

const withStatus = (status: Parameters<typeof RecommendationModelSwitch>[0]['status'], ...texts: (string | RegExp)[]): Story => ({
  args: { status }, ...(texts.length ? { play: textPlay(...texts) } : {}),
})
const prebuilt = (run: (c: Scope, b: Scope) => Promise<unknown>, override?: Parameters<typeof discoverPage>[0]): Story => ({
  ...(override ? { parameters: { msw: discoverPage(override) } } : {}),
  play: async ({ canvas, canvasElement, userEvent }) => { await clickBtn(canvas, userEvent, 'Check for prebuilt now'); await run(canvas, bodyOf(canvasElement)) },
})

export const Ready: Story = { play: async ({ canvas }) => { await isChecked(canvas, 'switch', /Semantic search and recommendations/); await seeText(canvas, /series embedded/) } }
export const SwitchOff: Story = { play: async ({ args, canvas, userEvent }) => { await clickRole(canvas, userEvent, 'switch'); await calledWith(args.onSelect, 'off') } }
export const Off: Story = {
  args: { status: indexStatusOff },
  play: async ({ args, canvas, userEvent }) => {
    await isChecked(canvas, 'switch', undefined, false); await isDisabled(canvas, 'button', 'Check for prebuilt now')
    await clickRole(canvas, userEvent, 'switch'); await calledWith(args.onSelect, 'base')
  },
}
export const Indexing: Story = { args: { status: indexStatusBuilding }, play: async ({ canvas }) => { await seeText(canvas, /Indexing/); await seeRole(canvas, 'progressbar') } }
export const SwitchingModel: Story = {
  args: { status: { ...indexStatusReady, modelSwitching: true, vectorCount: 0 }, busy: true },
  play: async ({ canvas }) => {
    await seeText(canvas, /Switching model/); await isDisabled(canvas, 'switch')
    const bar = canvas.getByRole('progressbar', { name: 'Model download progress' })
    await expect(bar).not.toHaveAttribute('aria-valuenow')
    await expect(bar.querySelector('[data-striped]')).not.toBeNull()
    await expect(canvas.getByRole('button', { name: 'Check for prebuilt now' })).toBeDisabled()
  },
}
export const WaitingForDump = withStatus({ ...indexStatusMissing, dumpPresent: false }, /Waiting for the MangaBaka snapshot/)
export const NoIndexYet = withStatus({ ...indexStatusMissing, lastError: null }, /prebuilt vectors download automatically/)
export const WithErrors = withStatus(
  { ...indexStatusMissing, modelSwitchError: 'No prebuilt index exists for this model yet.' },
  /Model switch: No prebuilt index/, /Last error: The prebuilt index was built for a different model/,
)
export const StatusLoading = withStatus(undefined)
export const CustomDescription: Story = { args: { description: 'Needed before Discover can suggest anything.' } }
export const CheckForPrebuilt = prebuilt((_, b) => seeText(b, /Downloaded .* embedded series/))
export const PrebuiltAlreadyCurrent = prebuilt((_, b) => seeText(b, 'The installed index is already current.'),
  postJson('/settings/recommendations/prebuilt/download', { installed: false, reason: 'The installed index is already current.', rowCount: null }))
export const PrebuiltDownloadFails = prebuilt((c) => isEnabled(c, 'button', 'Check for prebuilt now'),
  failApi('post', '/settings/recommendations/prebuilt/download', 502, 'The release server did not answer'))
