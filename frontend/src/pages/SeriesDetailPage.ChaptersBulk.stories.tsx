import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getJson } from '../../.storybook/mocks/api'
import { chaptersFor, scenarios, seriesMsw } from '../../.storybook/mocks/series'
import { noteCounts, readerNotes } from '../../.storybook/mocks/notes'
import { monoText } from '../../.storybook/monoText'
import { bodyOf, clickBtn, clickRole, dialogOf, isEnabled, noRole, noText, phoneViewport, route, seeRole, seeText, textPlay } from '../../.storybook/storyHelpers'
import SeriesDetailPage from './SeriesDetailPage'

const at = (id: number, query = '') => route('/series/:id', [`/series/${id}${query}`])

const meta = {
  title: 'Pages/SeriesDetailPage/ChaptersBulk',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1, '?tab=chapters'), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>
type PlayContext = Parameters<NonNullable<Story['play']>>[0]

const filesGone = seriesMsw(getJson('/chapter', () => chaptersFor(1, { ...scenarios[1].shape, fileMissing: Array.from({ length: 40 }, (_, i) => i + 1) })))
const withNoteCounts = seriesMsw(getJson('/series/:id/notes/counts', noteCounts), getJson('/chapters/:id/notes', readerNotes))
const selectThreeChapters = async ({ canvas, userEvent }: PlayContext) => {
  await clickBtn(canvas, userEvent, 'Select')
  for (const row of (await canvas.findAllByRole('row', { selected: false })).slice(0, 3)) await userEvent.click(row)
  await seeText(canvas, '3 selected')
}

export const ChapterFilesMissing: Story = {
  parameters: { msw: filesGone },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, /chapters have no file on disk/)
    await clickRole(canvas, userEvent, 'radio', /^File missing/)
    await waitFor(() => expect(canvas.getAllByText('File missing').length).toBeGreaterThan(5))
    await userEvent.click(canvas.getAllByRole('button', { name: 'Relink files' })[0])
    await seeRole(bodyOf(canvasElement), 'dialog')
  },
}

export const ChapterFilesMissingPhone: Story = {
  globals: phoneViewport.globals,
  parameters: { ...phoneViewport.parameters, msw: filesGone },
  play: textPlay(/chapters have no file on disk/),
}

export const SelectModeBulkBar: Story = {
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await isEnabled(ctx.canvas, 'button', 'Download')
    await isEnabled(ctx.canvas, 'button', 'More')
    await noRole(ctx.canvas, 'button', 'Unlink')
  },
}

export const SelectModeMoreMenu: Story = {
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await clickBtn(ctx.canvas, ctx.userEvent, 'More')
    const page = bodyOf(ctx.canvasElement)
    await seeRole(page, 'menuitem', "Don't want")
    await expect(page.getByRole('menuitem', { name: 'Link to file' })).toBeVisible()
    await expect(page.getByRole('menuitem', { name: 'Unlink' })).toBeVisible()
  },
}

export const SelectModeDeleteMenu: Story = {
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await clickBtn(ctx.canvas, ctx.userEvent, 'Delete')
    const page = bodyOf(ctx.canvasElement)
    await seeRole(page, 'menuitem', 'Delete files')
    await clickRole(page, ctx.userEvent, 'menuitem', 'Remove chapters')
    const dialog = await dialogOf('Remove 3 chapters?', ctx.canvasElement)
    await expect(dialog.getByText(/Removing the rows and everyone's read history for them can't be undone\.$/)).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Remove 3 chapters' })).toBeVisible()
    await clickBtn(dialog, ctx.userEvent, 'Cancel')
    await waitFor(() => expect(page.queryByRole('dialog', { name: 'Remove 3 chapters?' })).toBeNull())
    await expect(ctx.canvas.getByRole('button', { name: 'Delete' })).toBeVisible()
  },
}

export const SelectModePhone: Story = {
  ...phoneViewport,
  play: async (ctx) => {
    await selectThreeChapters(ctx)
    await clickBtn(ctx.canvas, ctx.userEvent, 'Actions')
    await seeRole(bodyOf(ctx.canvasElement), 'menuitem', 'Download')
  },
}

export const ChapterNotes: Story = {
  parameters: { msw: withNoteCounts },
  play: async ({ canvas, userEvent, canvasElement }) => {
    const name = /^Notes on .*Ch\. 2: 1 yours, 2 shared$/
    await clickBtn(canvas, userEvent, name)
    const docBody = bodyOf(canvasElement)
    await seeRole(docBody, 'dialog', name)
    await seeText(docBody, /Best fight so far/)
    await noText(docBody, 'Tap to show')
  },
}

export const ChapterNoteDeleteKeepsPopover: Story = {
  parameters: { msw: withNoteCounts },
  play: async ({ canvas, userEvent, canvasElement }) => {
    const name = /^Notes on .*Ch\. 2: 1 yours, 2 shared$/
    await clickBtn(canvas, userEvent, name)
    const docBody = bodyOf(canvasElement)
    const popover = await dialogOf(name, canvasElement)
    await userEvent.click((await popover.findAllByRole('button', { name: 'Delete' }))[0])
    const confirm = await dialogOf(/^Delete this (note|reply)\?$/, canvasElement)
    await clickBtn(confirm, userEvent, 'Cancel')
    await waitFor(() => expect(docBody.queryByRole('dialog', { name: /^Delete this (note|reply)\?$/ })).toBeNull())
    await expect(docBody.getByRole('dialog', { name })).toBeVisible()
  },
}

export const RemoveChaptersWarnsAboutNotes: Story = {
  parameters: { msw: withNoteCounts },
  play: async ({ canvas, userEvent, canvasElement }) => {
    await clickBtn(canvas, userEvent, 'Select')
    const row = (await canvas.findByRole('button', { name: /^Notes on .*Ch\. 3: 0 yours, 1 shared$/ })).closest('tr')!
    await userEvent.click(within(row).getAllByText(/Ch\.\s?3$/)[0])
    await clickBtn(canvas, userEvent, 'Delete')
    const docBody = bodyOf(canvasElement)
    await clickRole(docBody, userEvent, 'menuitem', 'Remove chapters')
    await seeText(docBody, /1 note on them is deleted too\./)
  },
}

export const FilesTab: Story = { parameters: at(1, '?tab=files'), play: textPlay(monoText(/Bonus booklet/)) }
