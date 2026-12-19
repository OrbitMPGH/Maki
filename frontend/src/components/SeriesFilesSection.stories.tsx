import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { delJson, getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { chaptersFor, filesFor, seriesMsw } from '../../.storybook/mocks/series'
import { monoText } from '../../.storybook/monoText'
import { clickBtn, dialogOf, noRole, noText, seeRole, seeText, textPlay, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import { SeriesFilesSection } from './SeriesFilesSection'

const files = () => filesFor(1, chaptersFor(1))
const linked = () => files().filter((f) => f.status === 'linked')
const filesMsw = (...h: HttpHandler[]) => ({ parameters: { msw: seriesMsw(...h) } })
async function openDeleteSelected(canvas: Scope, u: ClickUser, el: HTMLElement) {
  const select = await canvas.findByRole('button', { name: 'Select' })
  await waitFor(() => expect(select).toBeEnabled())
  await u.click(select)
  await clickBtn(canvas, u, /select all on disk/i)
  await clickBtn(canvas, u, /delete selected/i)
  return dialogOf(undefined, el)
}
const checkNoClip = (selector: string): Story['play'] => async ({ canvasElement, canvas }) => {
  await canvas.findAllByText('Ch. 12')
  const els = [...canvasElement.querySelectorAll<HTMLElement>(selector)]
  await expect(els.length).toBeGreaterThan(9)
  for (const el of els) await expect(el.scrollWidth).toBeLessThanOrEqual(el.clientWidth)
}
const meta = { component: SeriesFilesSection, tags: ['ai-generated'], args: { seriesId: 1 }, parameters: { layout: 'padded', msw: seriesMsw() } } satisfies Meta<typeof SeriesFilesSection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, monoText(/Bonus booklet/), 'Vol. 3')
    await expect(canvas.getAllByRole('button', { name: 'Link chapters' })).toHaveLength(2)
    await noRole(canvas, 'button', /Change linked chapters of Bonus booklet/)
    await expect(canvas.getAllByRole('button', { name: /^Change linked chapters of / }).length).toBeGreaterThan(0)
  },
}
export const MostlyMissing: Story = {
  ...filesMsw(getJson('/series/:id/files', files().map((f) => ({ ...f, onDisk: false, status: 'missing' })))),
  play: async ({ canvas }) => { await seeText(canvas, /files listed for this series are missing from disk/); await noText(canvas, /need attention/) },
}
export const SelectAndDelete: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDeleteSelected(canvas, userEvent, canvasElement)
    await seeRole(d, 'button', 'Delete files')
    await clickBtn(d, userEvent, 'Cancel')
  },
}
export const BinRefusesDelete: Story = {
  ...filesMsw(delJson('/series/:id/files', { code: 'error.recycleBin.unavailable', error: 'No recycle bin', permanentDeleteAvailable: true }, 409)),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDeleteSelected(canvas, userEvent, canvasElement)
    await clickBtn(d, userEvent, 'Delete files')
    await seeRole(d, 'button', 'Delete permanently')
  },
}
export const AllLinked: Story = { ...filesMsw(getJson('/series/:id/files', linked())), play: checkNoClip('.files-cell-name .mono-value-head') }
export const JapaneseNames: Story = {
  ...filesMsw(getJson('/series/:id/files', linked().map((f, i) => ({ ...f, fileName: `よふかしのうた 第${i + 1}話.cbz`, relativePath: `よふかしのうた 第${i + 1}話.cbz` })))),
  play: checkNoClip('.files-cell-name .mono-value-tail'),
}
export const VolumeChapterRuns: Story = {
  ...filesMsw(getJson('/series/:id/files', files().filter((f) => f.isVolume).map((f) => ({ ...f, status: 'linked', mappedChapters: ['1', '2', '3', '4', '4.5', '6'] })))),
  play: textPlay('Ch. 1–4, 4.5, 6'),
}
export const Empty: Story = { ...filesMsw(getJson('/series/:id/files', [])), play: textPlay('No files in the series folder.') }
export const Scanning: Story = { ...filesMsw(getHang('/series/:id/files')), play: textPlay(/Scanning folder/) }
export const Reader: Story = {
  parameters: { auth: 'reader', msw: seriesMsw() },
  play: async ({ canvas }) => { await seeText(canvas, monoText(/Bonus booklet/)); await noRole(canvas, 'button', 'Relink files') },
}
export const FolderNotFound: Story = {
  ...filesMsw(getFail('/series/:id/files', 404, 'Series folder not found')),
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load the series folder"); await expect(canvas.getByText('Series folder not found')).toBeVisible(); await noText(canvas, 'No files in the series folder.') },
}
export const Offline: Story = {
  ...filesMsw(getFail('/series/:id/files', 503, 'Not available offline', 'offline.unavailable')),
  play: async ({ canvas }) => { await seeText(canvas, 'Not available offline'); await noText(canvas, 'No files in the series folder.') },
}
