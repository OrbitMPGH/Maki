import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { adminMe, getFail, getHang, getJson, signedInAs } from '../../../.storybook/mocks/api'
import { NOTES_CHAPTER, statefulNotes } from '../../../.storybook/mocks/notes'
import { layerHandlers } from '../../../.storybook/mocks/shell/use'
import {
  bodyOf, clickBtn, clickRole, clickText, isChecked, isDisabled, noRole, noText,
  phoneViewport, seeRole, seeText, type Scope,
} from '../../../.storybook/storyHelpers'
import NotesPanel from './NotesPanel'

const stateful = layerHandlers(() => statefulNotes())
const meta = {
  component: NotesPanel, tags: ['ai-generated'], parameters: { layout: 'fullscreen' },
  args: { opened: true, onClose: fn(), chapterId: NOTES_CHAPTER, seriesId: 1, chapterLabel: 'Chapter 132', pageCount: 18 },
} satisfies Meta<typeof NotesPanel>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const panelStory = (play: (b: Scope, ctx: PlayCtx) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra,
  play: async (ctx) => { await play(bodyOf(ctx.canvasElement), ctx) },
})

export const SeriesPage = panelStory(async (b) => {
  await seeRole(b, 'dialog', 'Notes, Chapter 132')
  await seeText(b, /tea cups/, 'Note deleted')
  await noRole(b, 'radio', 'This page')
})
export const PhoneSheet = panelStory(async (b, { canvasElement }) => {
  const sheet = await b.findByRole('dialog', { name: 'Notes, Chapter 132' })
  await seeText(b, /Best fight so far/)
  const view = canvasElement.ownerDocument.defaultView!
  await waitFor(() => {
    const box = sheet.getBoundingClientRect()
    expect(Math.round(box.width)).toBe(view.innerWidth)
    expect(Math.round(box.bottom)).toBe(view.innerHeight)
  })
  const picker = b.getByRole('radio', { name: 'This page' }).closest('.mantine-SegmentedControl-root')!
  await expect(picker.getBoundingClientRect().top - picker.closest('.notes-panel')!.getBoundingClientRect().top).toBeGreaterThanOrEqual(12)
}, { args: { inReader: true, page: 11, pinPage: 11, onGoToPage: fn() }, ...phoneViewport })
export const UnfinishedChapterFoldsOthers = panelStory(async (b, { userEvent }) => {
  await seeText(b, /tea cups/)
  await waitFor(() => expect(b.getAllByText('Tap to show').length).toBeGreaterThan(0))
  await noText(b, /Best fight so far/)
  await userEvent.click((await b.findAllByRole('button', { name: /^Rin/ }))[1])
  await seeText(b, /Best fight so far/)
}, { args: { spoilerGuard: true } })
export const InReaderThisPage = panelStory(async (b) => {
  await seeText(b, /Best fight so far/)
  await isChecked(b, 'radio', 'This page')
  await noText(b, /tea cups/)
  await isChecked(b, 'checkbox', 'Pin to page 12')
}, { args: { inReader: true, page: 11, pinPage: 11, onGoToPage: fn() } })
export const InReaderPageWithoutNotes = panelStory(async (b, { userEvent }) => {
  await isChecked(b, 'radio', 'Whole chapter')
  await clickText(b, userEvent, 'This page')
  await seeText(b, 'No notes on this page.')
  await clickBtn(b, userEvent, 'Show the whole chapter')
  await seeText(b, /tea cups/)
}, { args: { inReader: true, page: 4, pinPage: 4 } })
export const OpenedOnAThread = panelStory(async (b, { canvasElement }) => {
  await seeText(b, /last line reads differently/)
  await waitFor(() => expect(canvasElement.ownerDocument.getElementById('note-thread-3')).toHaveAttribute('data-highlight'))
}, { args: { initialThreadId: 3 } })
export const AddingANote = panelStory(async (b, { userEvent }) => {
  await userEvent.type(await b.findByRole('textbox', { name: 'Write a note' }), 'Look at the window')
  await clickBtn(b, userEvent, 'Add note')
  await seeText(b, 'Look at the window')
  await waitFor(() => expect(b.getByRole('textbox', { name: 'Write a note' })).toHaveValue(''))
}, { beforeEach: stateful, args: { inReader: true, page: 6, pinPage: 6 } })
export const AddingAnUnpinnedNoteLeavesThePageFilter = panelStory(async (b, { userEvent }) => {
  await userEvent.type(await b.findByRole('textbox', { name: 'Write a note' }), 'About the whole chapter')
  await clickRole(b, userEvent, 'checkbox', 'Pin to page 7')
  await clickBtn(b, userEvent, 'Add note')
  await seeText(b, 'About the whole chapter')
  await isChecked(b, 'radio', 'Whole chapter')
}, { beforeEach: stateful, args: { inReader: true, page: 6, pinPage: 6 } })
export const NoNotesYet = panelStory((b) => seeText(b, 'No notes on this chapter yet.'), { parameters: { msw: [getJson('/chapters/:id/notes', [])] } })
export const Loading = panelStory((b) => seeRole(b, 'dialog'), { parameters: { msw: [getHang('/chapters/:id/notes')] } })
export const OfflineNeedsAConnection = panelStory(async (b) => {
  await seeText(b, 'Notes need a connection')
  await isDisabled(b, 'textbox', 'Write a note')
}, { parameters: { msw: [getFail('/chapters/:id/notes', 503, 'Not available offline', 'offline.unavailable')] } })
export const FailsToLoad = panelStory(async (b) => {
  await seeText(b, "Couldn't load the notes")
  await seeRole(b, 'button', 'Retry')
}, { parameters: { msw: [getFail('/chapters/:id/notes')] } })
export const SingleUserMode = panelStory(async (b) => {
  await seeRole(b, 'textbox', 'Write a note')
  await waitFor(() => expect(b.queryByRole('radio', { name: 'Shared' })).toBeNull())
}, { parameters: { msw: [signedInAs({ ...adminMe, singleUser: true })] }, args: { chapterId: 5 } })
