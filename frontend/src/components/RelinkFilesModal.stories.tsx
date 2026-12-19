import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http } from 'msw'
import { api, failApi, neverResolve, postJson } from '../../.storybook/mocks/api'
import { relinkPlan, seriesMsw } from '../../.storybook/mocks/series'
import { bodyOf, clickBtn, clickRole, dialogOf, isChecked, seeText, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import { RelinkFilesModal } from './RelinkFilesModal'

const meta = {
  component: RelinkFilesModal, tags: ['ai-generated'], args: { seriesId: 1, opened: true, onClose: fn() }, parameters: { msw: seriesMsw() },
} satisfies Meta<typeof RelinkFilesModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const applied = fn()
const relink = (run: (d: Scope, u: PlayCtx['userEvent'], el: HTMLElement, args: PlayCtx['args']) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra,
  play: async ({ args, canvasElement, userEvent }) => { await run(await dialogOf('Relink files', canvasElement), userEvent, canvasElement, args) },
})
const openConfirm = async (d: Scope, u: ClickUser, el: HTMLElement, pickRadio = true) => {
  if (pickRadio) await clickRole(d, u, 'radio', /^Move them to the recycle bin/)
  await clickBtn(d, u, /^Relink \d+ chapters? and remove$/)
  return dialogOf('Move 1 file to the recycle bin?', el)
}
const disabledPlan = (handler: Parameters<typeof seriesMsw>[0], text: string | RegExp) => relink(async (d) => {
  await seeText(d, text); await expect(d.getByRole('button', { name: 'Relink' })).toBeDisabled()
}, { parameters: { msw: seriesMsw(handler) } })

export const Plan = relink((d) => isChecked(d, 'checkbox', /Trust .*v01/))
export const ExcludeAFile = relink(async (d, u) => {
  await clickRole(d, u, 'checkbox', /Trust .*v01/); await isChecked(d, 'checkbox', /Trust .*v01/, false)
})
export const NothingToChange = relink((d) => seeText(d, /already on the best file available/), {
  parameters: { msw: seriesMsw(postJson('/series/:id/relink/plan', { ...relinkPlan(1), files: [], chapters: [], moved: 0, supersededCount: 0, supersededBytes: 0, unrecognized: 0 })) },
})
export const Planning = disabledPlan(http.post(api('/series/:id/relink/plan'), neverResolve), /Reading the folder and every volume archive/)
export const PlanFails = disabledPlan(failApi('post', '/series/:id/relink/plan', 500, 'The folder could not be read'), 'Could not build a plan for this series.')
export const ReaderCannotDeleteLeftovers = relink(async (d) => {
  await expect(await d.findByRole('radio', { name: /^Move them to the recycle bin/ })).toBeDisabled()
  await expect(d.getByText('Deleting files needs the Delete series permission.')).toBeVisible()
}, { parameters: { auth: 'reader', msw: seriesMsw() } })
export const DeleteLeftoversAsksFirst = relink(async (d, u, el) => {
  applied.mockClear()
  const b = bodyOf(el)
  const confirm = await openConfirm(d, u, el)
  await expect(confirm.getByText(/ - Ch\.1\.cbz$/)).toBeVisible()
  await expect(confirm.getByText(/can be restored from Settings until the bin empties\.$/)).toBeVisible()
  await clickBtn(confirm, u, 'Cancel')
  await waitFor(() => expect(b.queryByRole('dialog', { name: 'Move 1 file to the recycle bin?' })).toBeNull())
  await expect(applied).not.toHaveBeenCalled()
  await clickBtn(await openConfirm(d, u, el, false), u, 'Relink and remove 1 file')
  await waitFor(() => expect(applied).toHaveBeenCalledOnce())
}, { parameters: { msw: seriesMsw(postJson('/series/:id/relink', () => { applied(); return { moved: 2, superseded: 1, deleted: 1, kept: 0, failed: 0, freedBytes: 18_000_000 } })) } })
export const EscapeClosesOnlyTheConfirm = relink(async (d, u, el, args) => {
  const b = bodyOf(el)
  await openConfirm(d, u, el); await u.keyboard('{Escape}')
  await waitFor(() => expect(b.queryByRole('dialog', { name: 'Move 1 file to the recycle bin?' })).toBeNull())
  await expect(args.onClose).not.toHaveBeenCalled()
  await expect(b.getByRole('dialog', { name: 'Relink files' })).toBeVisible()
})
