import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { spyJson } from '../../../.storybook/mocks/api'
import { seriesConversionRestorable } from '../../../.storybook/mocks/series'
import { bodyOf, calledTimes, clickBtn, clickRole, dialogOf, isChecked, isDisabled, isEnabled, seeText, type Scope } from '../../../.storybook/storyHelpers'
import type { UndoConversionRequest } from '../../api/pageConversion'
import { UndoConversionModal } from './UndoConversionModal'

const meta = {
  component: UndoConversionModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn(), seriesId: 1, history: seriesConversionRestorable },
} satisfies Meta<typeof UndoConversionModal>
export default meta

type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const NEVER = 'Also set this series to Never'
let sent: UndoConversionRequest | null = null
const inUndo = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, extra?: Partial<Story>): Story => ({
  ...extra, play: async (ctx) => run(await dialogOf('Undo conversion', ctx.canvasElement), ctx),
})
const undoStory = (res: { restored: number; skipped: number; reasons: string[] }, run: (d: Scope, ctx: PlayCtx) => Promise<void>): Story => inUndo(run, {
  parameters: { msw: [spyJson<UndoConversionRequest>('post', '/series/:id/pageconversion/undo', (b) => { sent = b }, res)] },
  beforeEach: () => { sent = null },
})

export const RestoreOriginals = undoStory({ restored: 48, skipped: 0, reasons: [] }, async (d, { args, canvasElement, userEvent }) => {
  await seeText(d, '48 files have their original in the trash (2.5 GB).', 'The others were converted on download or their original has been purged.', 'Converted with')
  for (const s of ['WebP, High', 'AVIF, Balanced, PNG lossless']) await expect(d.getByText(s, { exact: true })).toBeVisible()
  await isChecked(d, 'radio', 'Restore the originals'); await isEnabled(d, 'checkbox', NEVER)
  await clickBtn(d, userEvent, 'Undo')
  await seeText(bodyOf(canvasElement), 'Restored 48 files')
  await calledTimes(args.onClose, 1)
  expect(sent).toEqual({ setNever: false, convertAgain: false })
})
export const RestoreAndConvertAgain = undoStory({ restored: 48, skipped: 0, reasons: ['48 files are queued for conversion.'] }, async (d, { canvasElement, userEvent }) => {
  await clickRole(d, userEvent, 'checkbox', NEVER)
  await clickRole(d, userEvent, 'radio', 'Restore and convert again with the current settings')
  await isDisabled(d, 'checkbox', NEVER); await isChecked(d, 'checkbox', NEVER, false)
  await clickBtn(d, userEvent, 'Undo')
  await seeText(bodyOf(canvasElement), '48 files are queued for conversion.')
  expect(sent).toEqual({ setNever: false, convertAgain: true })
})
export const RestoreAndSetToNever = undoStory({ restored: 1, skipped: 0, reasons: [] }, async (d, { canvasElement, userEvent }) => {
  await clickRole(d, userEvent, 'checkbox', NEVER); await isChecked(d, 'checkbox', NEVER)
  await clickBtn(d, userEvent, 'Undo')
  await seeText(bodyOf(canvasElement), 'Restored 1 file')
  expect(sent).toEqual({ setNever: true, convertAgain: false })
})
export const SomeFilesSkipped = undoStory(
  { restored: 45, skipped: 3, reasons: ['3 files were skipped: their archive changed after it was converted.'] },
  async (d, { canvasElement, userEvent }) => { await clickBtn(d, userEvent, 'Undo'); await seeText(bodyOf(canvasElement), 'Restored 45 files', '3 files were skipped: their archive changed after it was converted.') },
)
export const NothingRestored = undoStory(
  { restored: 0, skipped: 48, reasons: ['A download is in flight for this series.'] },
  async (d, { canvasElement, userEvent }) => { await clickBtn(d, userEvent, 'Undo'); await seeText(bodyOf(canvasElement), 'Nothing was restored', 'A download is in flight for this series.') },
)
export const SingleFile = inUndo(async (d) => {
  await seeText(d, '1 file has its original in the trash (50 MB).')
  await expect(d.getByText('Lossless', { exact: true })).toBeVisible()
}, { args: { history: { ...seriesConversionRestorable, restorableFiles: 1, restorableBytes: 52_428_800, checkedWith: ['lossless'] } } })
export const Cancel = inUndo(async (d, { args, userEvent }) => { await clickBtn(d, userEvent, 'Cancel'); await calledTimes(args.onClose, 1) })
