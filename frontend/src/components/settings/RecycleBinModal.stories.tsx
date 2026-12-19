import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { daysAgo, daysAhead, getJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { recycleBin } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, clickRole, dialogOf, isDisabled, isEnabled, openDialog, seeRole, seeText,
  type Scope,
} from '../../../.storybook/storyHelpers'
import type { RecycleBin, RecycleBinEntry } from '../../api/recycleBin'
import { RecycleBinModal } from './RecycleBinModal'

const MB = 1024 ** 2
const removedSeries: RecycleBinEntry[] = Array.from({ length: 24 }, (_, i) => {
  const fileName = `The Ninth Kitchen - c${String(i + 1).padStart(3, '0')}.cbz`
  return {
    id: 100 + i, seriesId: 2, seriesTitle: 'The Ninth Kitchen', seriesExists: true, fileName,
    relativePath: `The Ninth Kitchen (2019)/${fileName}`, size: 22 * MB, reason: 'seriesDelete',
    deletedAt: daysAgo(0.05), deletedBy: 'Maki', expiresAt: daysAhead(14), missing: false,
    chapters: [{ number: i + 1, volume: Math.floor(i / 8) + 1, language: 'en' }],
  }
})
const fullBin: RecycleBin = {
  ...recycleBin,
  totalBytes: recycleBin.totalBytes + removedSeries.length * 22 * MB,
  entries: [...recycleBin.entries, ...removedSeries],
}
const withBin = (bin: RecycleBin) => settingsMsw(getJson('/recyclebin', bin))

const meta = {
  component: RecycleBinModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { msw: withBin(fullBin) },
} satisfies Meta<typeof RecycleBinModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const groupOf = async (m: Scope, name: string) => within(await m.findByRole('region', { name }))
const binStory = (run: (m: Scope, ctx: PlayCtx) => Promise<void>, bin?: RecycleBin): Story => ({
  ...(bin ? { parameters: { msw: withBin(bin) } } : {}),
  play: async (ctx) => run(await dialogOf('Recycle bin', ctx.canvasElement), ctx),
})

export const Default = binStory(async (m) => {
  await seeText(m, 'Lanterns Over Kasumi - c131.cbz', 'No longer in the library', 'The file is missing from the bin folder.', '27 files, 840 MB')
  const kitchen = await groupOf(m, 'The Ninth Kitchen')
  await waitFor(() => expect(kitchen.getByRole('button', { expanded: false })).toBeVisible())
  await waitFor(() => expect(kitchen.getByText('The Ninth Kitchen - c001.cbz')).not.toBeVisible())
})
export const ExpandGroup = binStory(async (m, { userEvent }) => {
  const kitchen = await groupOf(m, 'The Ninth Kitchen')
  await userEvent.click(await kitchen.findByRole('button', { expanded: false }))
  await seeText(kitchen, 'The Ninth Kitchen - c001.cbz')
  await waitFor(() => expect(kitchen.getAllByRole('button', { name: /^Restore (?!all of )/ })).toHaveLength(24))
})
export const FilterBySearch = binStory(async (m, { userEvent }) => {
  await m.findByText('Lanterns Over Kasumi - c131.cbz')
  await userEvent.type(await m.findByRole('textbox', { name: 'Filter by series or file' }), 'petal')
  await seeText(m, 'Iron Petal Academy - c12.cbz', 'Showing 1 of 27 files')
  await waitFor(() => expect(m.queryByText('Lanterns Over Kasumi - c131.cbz')).toBeNull())
})
export const FilterByReason = binStory(async (m, { userEvent }) => {
  await m.findByText('Lanterns Over Kasumi - c131.cbz')
  await clickRole(m, userEvent, 'tab', /Removed series/)
  await waitFor(() => expect(m.queryByText('Lanterns Over Kasumi - c131.cbz')).toBeNull())
  await seeRole(m, 'region', 'The Ninth Kitchen')
  await seeText(m, 'Cloudless Archipelago (whole series).cbz')
})
export const RestoreAll = binStory(async (m, { canvasElement, userEvent }) => {
  await clickBtn(await groupOf(m, 'The Ninth Kitchen'), userEvent, /^Restore all of /)
  await seeText(bodyOf(canvasElement), 'Restored 24 files')
})
export const DeleteAllConfirm = binStory(async (m, { canvasElement, userEvent }) => {
  const d = await openDialog(await groupOf(m, 'The Ninth Kitchen'), userEvent, /^Delete all of .* permanently$/, 'Delete 24 files permanently?', canvasElement)
  await seeText(d, "Every file from The Ninth Kitchen in the bin goes from disk. This can't be undone.")
})
export const EmptyConfirm = binStory(async (m, { canvasElement, userEvent }) => {
  await m.findByRole('button', { name: 'Empty bin' })
  await isEnabled(m, 'button', 'Empty bin')
  const d = await openDialog(m, userEvent, 'Empty bin', 'Empty the recycle bin?', canvasElement)
  await seeText(d, /^Every file in the bin, 27 files and .+, goes from disk\. This can't be undone\.$/)
  await seeRole(d, 'button', 'Delete 27 files')
})
export const Empty = binStory(async (m) => {
  await seeText(m, 'The recycle bin is empty')
  await isDisabled(m, 'button', 'Empty bin')
}, { ...recycleBin, entries: [], totalBytes: 0 })
export const EscapeClosesOnlyTheConfirm = binStory(async (m, { args, canvasElement, userEvent }) => {
  const body = bodyOf(canvasElement)
  await m.findByRole('button', { name: 'Empty bin' })
  await isEnabled(m, 'button', 'Empty bin')
  await openDialog(m, userEvent, 'Empty bin', 'Empty the recycle bin?', canvasElement)
  await userEvent.keyboard('{Escape}')
  await waitFor(() => expect(body.queryByRole('dialog', { name: 'Empty the recycle bin?' })).toBeNull())
  await expect(args.onClose).not.toHaveBeenCalled()
  await seeRole(body, 'dialog', 'Recycle bin')
})
