import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, within } from 'storybook/test'
import { failApi, getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { renamePlan, seriesMsw } from '../../.storybook/mocks/series'
import { bodyOf, clickBtn, dialogOf, isDisabled, isEnabled, phoneViewport, seeText, type Scope } from '../../.storybook/storyHelpers'
import { RenameSeriesModal } from './RenameSeriesModal'

const meta = { component: RenameSeriesModal, tags: ['ai-generated'], args: { seriesId: 1, opened: true, onClose: fn() }, parameters: { msw: seriesMsw() } } satisfies Meta<typeof RenameSeriesModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const previewing = (plan: ReturnType<typeof renamePlan>) => seriesMsw(getJson('/series/:id/rename/preview', plan))
const rename = (run: (d: Scope, u: PlayCtx['userEvent']) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra, play: async ({ canvasElement, userEvent }) => { await run(await dialogOf('Rename files', canvasElement), userEvent) },
})
export const RenameApplies = rename(async (d, u) => { await isEnabled(d, 'button', 'Rename files'); await clickBtn(d, u, 'Rename files') }, { args: { onClose: fn() } })
export const AlreadyMatches = rename((d) => seeText(d, /already match the current naming formats/), {
  parameters: { msw: previewing(renamePlan(1, { hasChanges: false, folderChanged: false, files: [] })) },
})
export const Conflicts = rename(async (d) => { await seeText(d, 'Two chapters want one name'); await isDisabled(d, 'button', 'Rename files') }, { parameters: { msw: previewing(renamePlan(1, { conflicts: ['Lanterns Over Kasumi (2021) - c004.cbz', 'Lanterns Over Kasumi (2021) - c008.cbz'] })) } })
export const RefusedSaysWhy = rename(async (d, u) => {
  await isEnabled(d, 'button', 'Rename files'); await clickBtn(d, u, 'Rename files')
  await seeText(d, 'Nothing was renamed', /active download/); await isDisabled(d, 'button', 'Rename files')
}, { parameters: { msw: seriesMsw(failApi('post', '/series/:id/rename', 409, 'Series has an active download, wait for it to finish before renaming', 'error.seriesRename.activeDownload')) } })
export const FilesOnly: Story = { parameters: { msw: previewing(renamePlan(1, { folderChanged: false })) } }
export const Loading: Story = { parameters: { msw: seriesMsw(getHang('/series/:id/rename/preview')) } }
export const PreviewFails = rename((d) => seeText(d, "Couldn't preview the renames", 'The series folder is missing'), {
  parameters: { msw: seriesMsw(getFail('/series/:id/rename/preview', 500, 'The series folder is missing')) },
})
const LONG_TITLE = 'The Lantern Keeper of the Kasumi Night Market Who Never Learned to Sleep'
export const LongNamesOnPhone: Story = {
  globals: phoneViewport.globals,
  parameters: {
    msw: previewing(renamePlan(1, {
      folderFrom: LONG_TITLE, folderTo: `${LONG_TITLE} (2021) [Official] [Digital]`,
      files: [1, 2, 3].map((n) => ({ chapterFileId: 800 + n, from: `${LONG_TITLE} - Ch.${n}.cbz`, to: `${LONG_TITLE} (2021) - v01 c00${n} (Digital) [Official Translation] [SquareEnixMangaUpPlusEdition].cbz` })),
    })),
  },
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: 'Rename files' })
    await within(dialog).findAllByText(/SquareEnixMangaUpPlusEdition/)
    const names = dialog.querySelectorAll('.rename-to, .rename-from') as NodeListOf<HTMLElement>
    await expect(names.length).toBeGreaterThan(0)
    for (const name of names) await expect(name.scrollWidth).toBeLessThanOrEqual(name.clientWidth)
    const body = dialog.querySelector('.mantine-Modal-body') as HTMLElement
    await expect(body.scrollWidth).toBeLessThanOrEqual(body.clientWidth)
  },
}
