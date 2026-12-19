import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getFail, getJson, postJson } from '../../../.storybook/mocks/api'
import { libraryHandlers, librarySeries } from '../../../.storybook/mocks/library'
import { bodyOf, clickRole } from '../../../.storybook/storyHelpers'
import { ManualImport } from './ManualImport'

const listing = {
  path: '/downloads/Moth Orchard', parent: '/downloads', folders: [],
  files: [{ path: '/downloads/Moth Orchard/Moth Orchard v01.cbz', name: 'Moth Orchard v01.cbz', size: 48_000_000, volume: '1', volumeEnd: null, chapter: null }],
}
const meta = { component: ManualImport, tags: ['ai-generated'], parameters: { layout: 'padded', msw: libraryHandlers } } satisfies Meta<typeof ManualImport>
export default meta
type Story = StoryObj<typeof meta>

export const BrowseFailed: Story = {
  parameters: { msw: [getFail('/manualimport/browse', 500, 'Access to the path is denied.'), ...libraryHandlers] },
  play: async ({ canvas }) => { await expect(await canvas.findByRole('alert')).toHaveTextContent('Access to the path is denied.') },
}
export const PlanCannotImport: Story = {
  args: { initialPath: listing.files[0].path },
  parameters: {
    msw: [
      getJson('/manualimport/browse', listing),
      postJson('/manualimport/plan', {
        parsingFingerprint: 'x', path: listing.files[0].path, seriesId: librarySeries[0].id, seriesTitle: librarySeries[0].title,
        releaseName: '', files: [], error: 'No comic files were found here.', hasConflicts: false, newChapterCount: 0, replacedFileCount: 0, chapters: [],
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByPlaceholderText('Import into series'))
    await clickRole(bodyOf(canvasElement), userEvent, 'option', librarySeries[0].displayTitle)
    const alert = await canvas.findByRole('alert')
    await waitFor(() => expect(alert).toHaveTextContent('No comic files were found here.'))
  },
}
