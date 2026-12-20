import { getFail, getHang, getJson } from '@sb/mocks/api'
import { seriesMsw } from '@sb/mocks/series'
import { mswStory, bodyOf, called, clickBtn, expect, fn, isDisabled, noText, seeText, wf, within, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { LinkChaptersModal } from './LinkChaptersModal'

const meta = { component: LinkChaptersModal, tags: ['ai-generated'], args: { seriesId: 1, chapterIds: [1170, 1180], opened: true, onClose: fn() }, parameters: { msw: seriesMsw() } } satisfies Meta<typeof LinkChaptersModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const modalStory = (run: (d: Scope, raw: HTMLElement, ctx: PlayCtx) => Promise<void>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra, play: async (ctx) => { const raw = await bodyOf(ctx.canvasElement).findByRole('dialog'); await run(within(raw), raw, ctx) },
})
export const PickAFile = modalStory(async (d, raw) => { await wf(() => expect(raw).toHaveTextContent('Link 2 chapters to a file')); await seeText(d, /Bonus booklet/) })
export const LinkSelectedFile = modalStory(async (d, _raw, { args, userEvent }) => {
  await isDisabled(d, 'button', 'Link')
  await clickBtn(d, userEvent, /Bonus booklet/)
  await clickBtn(d, userEvent, 'Link')
  await called(args.onClose)
})
export const SingleChapter = modalStory(async (_d, raw) => { await expect(raw).toHaveTextContent('Link 1 chapter to a file') }, { args: { chapterIds: [1170] } })
export const NoFiles = modalStory(async (d) => { await seeText(d, 'No files found in the series folder.') }, { parameters: { msw: seriesMsw(getJson('/series/:id/files', [])) } })
export const LoadingFiles = mswStory(seriesMsw(getHang('/series/:id/files')))
export const LoadFailed = modalStory(async (d) => {
  await seeText(d, "Couldn't load the series folder")
  await expect(d.getByRole('button', { name: 'Retry' })).toBeVisible()
  await noText(d, 'No files found in the series folder.')
}, { parameters: { msw: seriesMsw(getFail('/series/:id/files', 500, 'The folder could not be read')) } })
