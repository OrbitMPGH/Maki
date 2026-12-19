import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { failApi, postJson, putJson } from '../../../.storybook/mocks/api'
import { seriesDto, seriesMsw } from '../../../.storybook/mocks/series'
import { bodyOf, clickBtn, clickText, dialogOf, isDisabled, isEnabled, noText, seeText, type Scope } from '../../../.storybook/storyHelpers'
import { EditMetadataModal, MetadataLock } from './EditMetadataModal'

const meta = {
  component: EditMetadataModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn(), series: seriesDto(1) },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof EditMetadataModal>
export default meta

type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const titleOf = (d: Scope) => d.findByRole('textbox', { name: /^title/i })
const inModal = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, extra?: Partial<Story>): Story => ({
  ...extra, play: async (ctx) => run(await dialogOf(undefined, ctx.canvasElement), ctx),
})

export const Default = inModal(async (d) => {
  await waitFor(() => expect(d.getByRole('textbox', { name: /^title/i })).toHaveValue('Lanterns Over Kasumi'))
  await isDisabled(d, 'button', 'Save')
})
export const EditingTitleEnablesSave = inModal(async (d, { userEvent }) => {
  const title = await titleOf(d)
  await userEvent.clear(title)
  await userEvent.type(title, 'Lanterns over Kasumi Valley')
  await isEnabled(d, 'button', 'Save')
})
export const SaveWritesAndCloses = inModal(async (d, { args, userEvent }) => {
  await userEvent.type(await titleOf(d), ' II')
  await clickBtn(d, userEvent, 'Save')
  await waitFor(() => expect(args.onClose).toHaveBeenCalled())
}, { args: { onClose: fn() }, parameters: { msw: seriesMsw(putJson('/series/:id/metadata', { lockedFields: ['title'], refreshed: true, coverRestored: false })) } })
export const SaveFails = inModal(async (d, { userEvent }) => {
  await userEvent.type(await titleOf(d), '!')
  await clickBtn(d, userEvent, 'Save')
}, { parameters: { msw: seriesMsw(failApi('put', '/series/:id/metadata', 400, 'Total chapters cannot be negative')) } })
export const LockedFields = inModal(async (d) => {
  await waitFor(() => expect(d.getAllByRole('button', { name: /reset to provider/i }).length).toBeGreaterThanOrEqual(2))
}, { args: { series: seriesDto(1, { lockedFields: ['title', 'overview', 'genres', 'cover'] }) } })
export const ResetToProvider = inModal(async (d, { userEvent }) => {
  await userEvent.click((await d.findAllByRole('button', { name: /reset to provider/i }))[0])
}, { args: { series: seriesDto(1, { lockedFields: ['title'] }) }, parameters: { msw: seriesMsw(postJson('/series/:id/metadata/reset', { lockedFields: [], refreshed: true, coverRestored: false })) } })
export const EditingDetails = inModal(async (d, { userEvent }) => {
  const year = await d.findByRole('textbox', { name: /year/i })
  await userEvent.clear(year); await userEvent.type(year, '2015')
  await clickBtn(d, userEvent, /add title/i)
  await waitFor(() => expect(d.getAllByRole('textbox', { name: /alternative title/i })).toHaveLength(2))
  await isEnabled(d, 'button', 'Save')
}, { args: { series: seriesDto(1, { year: 2014, type: 'manga', contentRating: 'safe', authorStory: 'Aoi Haruno', altTitles: [{ title: 'カスミの灯', language: 'ja' }], lockedFields: ['year', 'authorStory'] }) } })
export const RatingAboveTheEditorsLimit = inModal(async (d) => {
  await seeText(d, /can't change its rating/i)
}, { args: { series: seriesDto(1, { contentRating: 'erotica' }) }, parameters: { auth: 'reader' } })
export const CoverFromAChapterPage = inModal(async (d, { canvasElement, userEvent }) => {
  await userEvent.click(await d.findByLabelText('Chapter'))
  await userEvent.click((await bodyOf(canvasElement).findAllByRole('option'))[0])
  await isEnabled(d, 'button', /use this page/i)
  await clickBtn(d, userEvent, /use this page/i)
})
export const CoverFromAUrlIsAdminOnly = inModal(async (d) => {
  await d.findByText('Source cover'); await noText(d, 'Image URL')
}, { parameters: { auth: 'reader' } })
export const CoverFromAUrl = inModal(async (d, { userEvent }) => {
  await clickText(d, userEvent, 'Image URL')
  await userEvent.type(await d.findByRole('textbox', { name: /image url/i }), 'https://example.com/poster.jpg')
  await isEnabled(d, 'button', 'Fetch')
})
export const Closed: Story = { args: { opened: false } }
export const LockIcon: StoryObj<typeof MetadataLock> = { render: () => <MetadataLock size={20} /> }
