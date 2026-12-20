import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failApi, neverResolve } from '../../../.storybook/mocks/api'
import { importPlans, importPlansLinked, importPlansRestore } from '../../../.storybook/mocks/operations/import'
import { bodyOf, clickBtn, clickText, dialogOf, noText, seeRole, seeText, type TextMatch } from '../../../.storybook/storyHelpers'
import { ImportPlanModal } from './ImportPlanModal'

type PlanItem = { folderName: string; metadataProviderId: string }
const planMsw = (build: (items: PlanItem[]) => unknown) => [
  http.post(api('/libraryimport/plan'), async ({ request }) => HttpResponse.json(build(((await request.json()) as { items: PlanItem[] }).items) as never)),
]
const bodyText = (...t: TextMatch[]) => async ({ canvasElement }: { canvasElement: HTMLElement }) => { await seeText(bodyOf(canvasElement), ...t) }
const meta = {
  component: ImportPlanModal, tags: ['ai-generated'],
  args: { rootFolderId: 1, onClose: fn(), items: [{ folderName: 'Starlit Ferry (2023) [Digital]', metadataProviderId: 'mb-30011' }, { folderName: 'Moth Orchard', metadataProviderId: 'mb-30012' }] },
} satisfies Meta<typeof ImportPlanModal>
export default meta
type Story = StoryObj<typeof meta>
const dlg = (el: HTMLElement) => dialogOf('Import preview', el)
export const MixedPlan: Story = {
  play: async ({ canvasElement }) => { await seeText(await dlg(canvasElement), '3 CBZs built', 'The folder holds no readable comic files.', /read off the file names until sources are found/, '2 files are left out') },
}
export const ExistingSeriesMerge: Story = {
  args: { items: [{ folderName: 'clockwork tea house', metadataProviderId: '10007' }] },
  parameters: { msw: planMsw(importPlansLinked) }, play: bodyText(/Imported into Clockwork Tea House/, 'Ch.2-14'),
}
export const ArchivedSeriesRestore: Story = {
  args: { items: [{ folderName: 'Lantern Keepers', metadataProviderId: '10009' }] },
  parameters: { msw: planMsw(importPlansRestore) },
  play: async ({ canvasElement }) => {
    const body = bodyOf(canvasElement)
    await seeText(body, 'Restore Lantern Keepers')
    await waitFor(() => expect(body.queryByText('In library')).not.toBeInTheDocument())
  },
}
export const PlanFailed: Story = { parameters: { msw: [failApi('post', '/libraryimport/plan', 500, 'The root folder is not readable')] }, play: bodyText('The root folder is not readable') }
export const Loading: Story = {
  parameters: { msw: [http.post(api('/libraryimport/plan'), neverResolve)] }, play: async ({ canvasElement }) => { await seeRole(bodyOf(canvasElement), 'dialog', 'Import preview') },
}
export const LargeImport: Story = {
  args: { items: Array.from({ length: 30 }, (_, n) => ({ folderName: n === 1 ? 'Moth Orchard' : `Starlit Ferry ${String(n + 1).padStart(2, '0')}`, metadataProviderId: `mb-${30100 + n}` })) },
  parameters: {
    msw: planMsw((items) => importPlans(items).map((p, i) =>
      i < 2 ? p : { ...p, folderAction: 'keep' as const, files: (p.files ?? []).slice(0, 1).map((f) => ({ ...f, name: `${p.folderName} - Ch.1.cbz` })), skipped: null },
    )),
  },
  play: async ({ canvasElement, userEvent }) => {
    const d = await dlg(canvasElement)
    await seeText(d, 'Worth a look (2)', 'The folder holds no readable comic files.')
    await noText(d, 'Starlit Ferry 05')
    await clickText(d, userEvent, 'All (30)')
    await seeText(d, 'Starlit Ferry 05')
    await noText(d, 'Starlit Ferry 05 - Ch.1.cbz')
    await clickBtn(d, userEvent, /Starlit Ferry 05/)
    await seeText(d, 'Starlit Ferry 05 - Ch.1.cbz')
    await userEvent.type(d.getByRole('textbox', { name: 'Find a folder' }), 'moth')
    await waitFor(() => expect(d.queryByText('Starlit Ferry 05')).toBeNull())
    await seeText(d, 'Moth Orchard')
  },
}
