import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { failApi } from '../../.storybook/mocks/api'
import { importEmpty, importFailed, importReady, importRunning, ratingImportHandlers } from '../../.storybook/mocks/insights'
import { bodyOf, clickBtn, clickRole, isDisabled, isEnabled, noRole, seeRole, seeText, type Scope } from '../../.storybook/storyHelpers'
import { RatingImportModal } from './RatingImportModal'

const meta = {
  component: RatingImportModal, tags: ['ai-generated'], parameters: { layout: 'fullscreen' },
  args: { service: 'anilist', label: 'AniList', opened: true, onClose: fn() },
} satisfies Meta<typeof RatingImportModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const modal = (run: (b: Scope, u: PlayCtx['userEvent'], onClose: PlayCtx['args']['onClose']) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra,
  play: async ({ args, canvasElement, userEvent }) => { await run(bodyOf(canvasElement), userEvent, args.onClose) },
})
const importState = (data: Parameters<typeof ratingImportHandlers>[0], text: string | RegExp, retry = false) => modal(async (b) => {
  await seeText(b, text); if (retry) await seeRole(b, 'button', 'Retry')
}, { parameters: { msw: ratingImportHandlers(data) } })

export const Ready = modal(async (b) => {
  await seeRole(b, 'dialog', 'Import ratings from AniList'); await seeText(b, '6 of 6 selected'); await isEnabled(b, 'button', 'Apply 6')
})
export const ApplyingASelection = modal(async (b, u, onClose) => {
  await b.findByText('6 of 6 selected')
  await clickRole(b, u, 'checkbox', 'Lanterns Over Kasumi'); await clickRole(b, u, 'checkbox', 'Snowfield Letters')
  await seeText(b, '4 of 6 selected'); await clickBtn(b, u, 'Apply 4'); await seeText(b, 'Imported 4 ratings')
  await waitFor(() => expect(onClose).toHaveBeenCalled())
})
export const SelectNone = modal(async (b, u) => {
  await b.findByText('6 of 6 selected'); await clickRole(b, u, 'checkbox', 'Select all')
  await seeText(b, '0 of 6 selected'); await isDisabled(b, 'button', 'Apply')
})
export const ReadingFromTracker = importState(importRunning, 'Reading your ratings from AniList…')
export const NothingDiffers = importState(importEmpty, 'Nothing to import')
export const TrackerError = importState(importFailed, /AniList refused the saved token/, true)
export const RequestFailed = modal((b) => seeText(b, 'Could not reach AniList.'), {
  parameters: { msw: [failApi('post', '/scrobble/import-ratings/:service/preview', 502, 'Could not reach AniList.'), ...ratingImportHandlers(importReady)] },
})
export const Closed = modal((b) => noRole(b, 'dialog'), { args: { opened: false } })
