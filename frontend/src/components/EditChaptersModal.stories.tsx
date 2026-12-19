import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { failApi, putJson } from '../../.storybook/mocks/api'
import { chaptersFor, seriesMsw } from '../../.storybook/mocks/series'
import { clickBtn, clickRole, dialogOf, isDisabled, seeText, type Scope } from '../../.storybook/storyHelpers'
import { EditChaptersModal } from './EditChaptersModal'

const chapters = chaptersFor(1, { limit: 12 })
const secondVolume = chapters.slice(0, 4).map((c, i) => ({ ...c, number: i + 1, volume: 2 }))
const volumeEntries = [{ ...chapters[10], number: null, volume: 3, title: null }, { ...chapters[11], number: null, volume: 4, title: null }]
const mixed = [...secondVolume, { ...chapters[10], number: null, volume: null, isOneShot: true, title: 'Bonus art' }]

const meta = {
  component: EditChaptersModal, tags: ['ai-generated'],
  args: { chapters: [chapters[4]], seriesChapters: chapters, opened: true, onClose: fn() },
  parameters: { msw: seriesMsw(putJson('/chapter/renumber', { edited: 4 }), putJson('/chapter/:id', { edited: 1 })) },
} satisfies Meta<typeof EditChaptersModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

async function setField(d: Scope, u: PlayCtx['userEvent'], name: string, val?: string, clear = false) {
  const box = await d.findByRole('textbox', { name })
  if (clear) await u.clear(box)
  if (val) await u.type(box, val)
}
const saveAndClose = async (d: Scope, { args, userEvent }: PlayCtx) => { await clickBtn(d, userEvent, 'Save'); await waitFor(() => expect(args.onClose).toHaveBeenCalled()) }
const modalStory = (title: string, run: (d: Scope, ctx: PlayCtx) => Promise<void>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra, play: async (ctx) => run(await dialogOf(title, ctx.canvasElement), ctx),
})

export const OneChapter = modalStory('Edit chapter', async (d, ctx) => { await setField(d, ctx.userEvent, 'Chapter', '41', true); await saveAndClose(d, ctx) })
export const NothingChangedYet = modalStory('Edit chapter', async (d) => { await isDisabled(d, 'button', 'Save') })
export const MergesIntoAnotherChapter = modalStory('Edit chapter', async (d, { userEvent }) => {
  await setField(d, userEvent, 'Chapter', '11', true)
  await d.findByText('Vol. 2 Ch. 11 is already a chapter. Saving merges the two.')
}, { args: { chapters: [chapters[11]] } })
export const CannotMergeIntoAnEditedChapter = modalStory('Edit chapter', async (d, { userEvent }) => {
  await setField(d, userEvent, 'Chapter', '6', true)
  await d.findByText("Vol. 1 Ch. 6 is already a chapter, and this one can't be merged into it.")
  await isDisabled(d, 'button', 'Save')
}, { args: { seriesChapters: chapters.map((c) => (c.number === 6 ? { ...c, editedAt: '2026-10-18T12:00:00Z' } : c)) } })
export const RestartedVolume = modalStory('Renumber chapters', async (d, ctx) => {
  await setField(d, ctx.userEvent, 'Start numbering at', '41')
  await d.findByText('Ch. 1–4 becomes Ch. 41–44')
  await saveAndClose(d, ctx)
}, { args: { chapters: secondVolume } })
export const SetTheVolume = modalStory('Renumber chapters', async (d, ctx) => {
  await clickRole(d, ctx.userEvent, 'checkbox', 'Set the volume')
  await setField(d, ctx.userEvent, 'Volume', '5')
  await saveAndClose(d, ctx)
}, { args: { chapters: secondVolume } })
export const MixedSelection = modalStory('Renumber chapters', async (d, { userEvent }) => {
  await setField(d, userEvent, 'Start numbering at', '41')
  await d.findByText('1 chapter has no number to move.')
}, { args: { chapters: mixed } })
export const VolumeEntriesOnly = modalStory('Set volume', async (d, { userEvent }) => {
  await clickRole(d, userEvent, 'checkbox', 'Set the volume')
  await d.findByText('A chapter with no number or title needs a volume.')
  await setField(d, userEvent, 'Volume', '5')
  await d.findByText('Two of these chapters would end up as the same chapter.')
  await isDisabled(d, 'button', 'Save')
}, { args: { chapters: volumeEntries } })
export const NumberTaken = modalStory('Renumber chapters', async (d, { args, userEvent }) => {
  await setField(d, userEvent, 'Start numbering at', '41')
  await clickBtn(d, userEvent, 'Save')
  await seeText(d, 'Ch. 41 is already a chapter of this series')
  await new Promise((r) => setTimeout(r, 400))
  await expect([...document.querySelectorAll('.maki-toast')].filter((t) => t.textContent?.includes('Ch. 41 is already'))).toHaveLength(0)
  const save = await d.findByRole('button', { name: 'Save' })
  await waitFor(() => { expect(save).toBeEnabled(); expect(args.onClose).not.toHaveBeenCalled() })
}, { args: { chapters: secondVolume }, parameters: { msw: seriesMsw(failApi('put', '/chapter/renumber', 409, 'Ch. 41 is already a chapter of this series', 'error.chapter.numberTaken')) } })
export const NoNumberNeedsATitle = modalStory('Edit chapter', async (d, { userEvent }) => {
  await setField(d, userEvent, 'Title', undefined, true)
  await d.findByText('A chapter with no number or volume needs a title.')
  await isDisabled(d, 'button', 'Save')
}, { args: { chapters: [{ ...chapters[4], number: null, volume: null, title: 'Extra' }] } })
