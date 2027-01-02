import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { relinkPlan, seriesMsw } from '../../.storybook/mocks/series'
import type { RelinkProblemReason } from '../api/hooks'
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
    await expect(within(dialog).getByText('7 on disk')).toBeVisible()
    await expect(within(dialog).getByText('5 missing')).toBeVisible()
    await expect(within(dialog).getByText('9 on disk')).toBeVisible()
    await expect(within(dialog).getByText('3 missing')).toBeVisible()
  },
}

const problem = (reason: RelinkProblemReason, folder: string | null = '/library/manga/Lanterns Over Kasumi') =>
  planning({
    ...relinkPlan(1),
    files: [],
    chapters: [],
    moved: 0,
    supersededCount: 0,
    supersededBytes: 0,
    unrecognized: 0,
    problem: { reason, folder },
  })

export const LibraryOffline: Story = {
  args: { onChangeFolder: fn() },
  parameters: { msw: problem('libraryOffline', '/library/manga') },
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText("The library folder can't be reached")).toBeVisible()
    await expect(within(dialog).getByText('/library/manga')).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Relink' })).toBeDisabled()
    await expect(within(dialog).queryByText(/missing|on disk/)).toBeNull()
    await expect(within(dialog).getByRole('button', { name: 'Try again' })).toBeEnabled()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Change folder' }))
    await expect(args.onChangeFolder).toHaveBeenCalledOnce()
  },
}

const shows = (title: string): Story['play'] => async ({ canvasElement }) => {
  const dialog = await dialogOf(canvasElement)
  await expect(await within(dialog).findByText(title)).toBeVisible()
  await expect(within(dialog).getByRole('button', { name: 'Relink' })).toBeDisabled()
}

export const FolderGone: Story = {
  parameters: { msw: problem('folderGone') },
  play: shows('The series folder is gone'),
}

export const FolderOutsideLibrary: Story = {
  parameters: { msw: problem('outsideLibrary') },
  play: shows('The folder leads outside the library'),
}

export const FolderUnreadable: Story = {
  parameters: { msw: problem('unreadable') },
  play: shows('Maki may not read this folder'),
}

export const FolderWithoutComics: Story = {
  parameters: { msw: problem('noComics') },
  play: shows('This folder holds no comic files'),
}

/** The folder answers again, and the plan takes the place of the reason. */
export const TryAgain: Story = {
  parameters: {
    msw: (() => {
      let asked = 0
      return seriesMsw(
        http.post(api('/series/:id/relink/plan'), () =>
          HttpResponse.json(
            asked++ === 0
              ? { ...relinkPlan(1), files: [], chapters: [], problem: { reason: 'folderGone', folder: '/library/manga/Lanterns' } }
              : relinkPlan(1),
          ),
        ),
      )
    })(),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Try again' }))
    await expect(await within(dialog).findByText('9 on disk')).toBeVisible()
    await expect(within(dialog).queryByText('The series folder is gone')).toBeNull()
  },
}

export const OneFolderEmpty: Story = {
  parameters: { msw: planning({ ...relinkPlan(1), emptyFolders: ['/library/manga/Lanterns Over Kasumi/Extras'] }) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('/library/manga/Lanterns Over Kasumi/Extras')).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: /^Relink \d+ chapters?$/ })).toBeEnabled()
  },
}

/** Chapters are missing and no file here holds one of them. */
export const NothingToGain: Story = {
  parameters: {
    msw: planning({
      ...relinkPlan(1),
      files: [],
      chapters: relinkPlan(1).chapters.map((c) => ({ ...c, state: 'missing', toLabel: null })),
      moved: 0,
      supersededCount: 0,
      supersededBytes: 0,
      unrecognized: 0,
    }),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('No file here holds a missing chapter.')).toBeVisible()
    await expect(within(dialog).getAllByText('12 missing')).toHaveLength(2)
    await expect(within(dialog).getByRole('button', { name: 'Nothing to relink' })).toBeDisabled()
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
