import { getFail, getHang, getJson, postJson } from '@sb/mocks/api'
import { chaptersFor, filesFor, seriesMsw } from '@sb/mocks/series'
import { mswStory, clickBtn, dialogOf, expect, fn, noRole, seeText, wf, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { LinkFileToChaptersModal } from './LinkFileToChaptersModal'

const files = filesFor(1, chaptersFor(1, { missing: [17, 18] }))
const meta = { component: LinkFileToChaptersModal, tags: ['ai-generated'], args: { seriesId: 1, file: files.find((f) => f.status === 'unlinked')!, onClose: fn() }, parameters: { msw: seriesMsw() } } satisfies Meta<typeof LinkFileToChaptersModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const modalStory = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra, play: async (ctx) => run(await dialogOf('Link chapters to this file', ctx.canvasElement), ctx),
})
export const UnlinkedVolume = modalStory(async (d) => { await wf(() => expect(d.getAllByRole('button', { pressed: false }).length).toBeGreaterThan(5)) })
export const PickChapters = modalStory(async (d, { userEvent }) => {
  const [row] = await d.findAllByRole('button', { pressed: false })
  await userEvent.click(row)
  await wf(() => expect(row).toHaveAttribute('aria-pressed', 'true'))
})
export const SelectMissing = modalStory(async (d, { userEvent }) => { await clickBtn(d, userEvent, /select missing/i) })
export const AlreadyLinkedFile: Story = { args: { file: files.find((f) => f.status === 'linked')! } }
export const Closed: Story = { args: { file: null } }
export const NoChapters = modalStory(async (d) => { await expect((await d.findByRole('button', { name: 'Add and link' })).closest('.modal-footer')).not.toBeNull() }, { parameters: { msw: seriesMsw(getJson('/chapter', [])) } })
export const LoadingChapters = mswStory(seriesMsw(getHang('/chapter')))
export const LoadFailed = modalStory(async (d) => { await seeText(d, "Couldn't load this series' chapters"); await expect(d.getByRole('button', { name: 'Retry' })).toBeVisible() }, { parameters: { msw: seriesMsw(getFail('/chapter', 500)) } })
export const NewChapter = modalStory(async (d, { args, userEvent }) => {
  await clickBtn(d, userEvent, 'New chapter')
  await userEvent.type(await d.findByRole('textbox', { name: 'Title' }), 'Bonus art')
  await clickBtn(d, userEvent, 'Add and link')
  await wf(() => { noRole(d, 'button', 'Add and link'); expect(args.onClose).not.toHaveBeenCalled() })
}, { parameters: { msw: seriesMsw(postJson('/chapter', { id: 999 })) } })
