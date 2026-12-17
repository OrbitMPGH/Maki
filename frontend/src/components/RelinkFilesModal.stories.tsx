import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { relinkPlan, seriesMsw } from '../../.storybook/mocks/series'
import { RelinkFilesModal } from './RelinkFilesModal'

const planning = (plan: ReturnType<typeof relinkPlan>) => seriesMsw(http.post(api('/series/:id/relink/plan'), () => HttpResponse.json(plan)))

const meta = {
  component: RelinkFilesModal,
  tags: ['ai-generated'],
  args: { seriesId: 1, opened: true, onClose: fn() },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof RelinkFilesModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Relink files' })

export const Plan: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(within(dialog).getByRole('checkbox', { name: /Trust .*v01/ })).toBeChecked())
  },
}

export const ExcludeAFile: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const box = await within(dialog).findByRole('checkbox', { name: /Trust .*v01/ })
    await userEvent.click(box)
    await waitFor(() => expect(box).not.toBeChecked())
  },
}

export const NothingToChange: Story = {
  parameters: {
    msw: planning({ ...relinkPlan(1), files: [], chapters: [], moved: 0, supersededCount: 0, supersededBytes: 0, unrecognized: 0 }),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/already on the best file available/)).toBeVisible()
  },
}

export const Planning: Story = {
  parameters: { msw: seriesMsw(http.post(api('/series/:id/relink/plan'), () => neverResolve())) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/Reading the folder and every volume archive/)).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Relink' })).toBeDisabled()
  },
}

export const PlanFails: Story = {
  parameters: { msw: seriesMsw(http.post(api('/series/:id/relink/plan'), () => failWith(500, 'The folder could not be read'))) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Could not build a plan for this series.')).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Relink' })).toBeDisabled()
  },
}

export const ReaderCannotDeleteLeftovers: Story = {
  parameters: { auth: 'reader', msw: seriesMsw() },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('radio', { name: /^Move them to the recycle bin/ })).toBeDisabled()
    // Said in the dialog, not only in a tip on a control touch cannot hover.
    await expect(within(dialog).getByText('Deleting files needs the Delete series permission.')).toBeVisible()
  },
}

const applied = fn()

/** Deleting the leftover files asks through ConfirmDialog first; Cancel applies nothing. */
export const DeleteLeftoversAsksFirst: Story = {
  parameters: {
    msw: seriesMsw(
      http.post(api('/series/:id/relink'), () => {
        applied()
        return HttpResponse.json({ moved: 2, superseded: 1, deleted: 1, kept: 0, failed: 0, freedBytes: 18_000_000 })
      }),
    ),
  },
  play: async ({ canvasElement, userEvent }) => {
    applied.mockClear()
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('radio', { name: /^Move them to the recycle bin/ }))
    await userEvent.click(within(dialog).getByRole('button', { name: /^Relink \d+ chapters? and remove$/ }))
    const confirm = await body.findByRole('dialog', { name: 'Move 1 file to the recycle bin?' })
    await expect(within(confirm).getByText(/ - Ch\.1\.cbz$/)).toBeVisible()
    await expect(within(confirm).getByText(/can be restored from Settings until the bin empties\.$/)).toBeVisible()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Move 1 file to the recycle bin?' })).toBeNull())
    await expect(applied).not.toHaveBeenCalled()
    await userEvent.click(within(dialog).getByRole('button', { name: /^Relink \d+ chapters? and remove$/ }))
    const again = await body.findByRole('dialog', { name: 'Move 1 file to the recycle bin?' })
    await userEvent.click(within(again).getByRole('button', { name: 'Relink and remove 1 file' }))
    await waitFor(() => expect(applied).toHaveBeenCalledOnce())
  },
}

/** Escape on the confirm closes only the confirm: Mantine listens for Escape once per open modal. */
export const EscapeClosesOnlyTheConfirm: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('radio', { name: /^Move them to the recycle bin/ }))
    await userEvent.click(within(dialog).getByRole('button', { name: /^Relink \d+ chapters? and remove$/ }))
    await body.findByRole('dialog', { name: 'Move 1 file to the recycle bin?' })
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Move 1 file to the recycle bin?' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
    await expect(body.getByRole('dialog', { name: 'Relink files' })).toBeVisible()
  },
}
