import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { librarySeries, libraryHandlers } from '../../../.storybook/mocks/library'
import { ManualImport } from './ManualImport'

const listing = {
  path: '/downloads/Moth Orchard',
  parent: '/downloads',
  folders: [],
  files: [
    { path: '/downloads/Moth Orchard/Moth Orchard v01.cbz', name: 'Moth Orchard v01.cbz', size: 48_000_000, volume: '1', volumeEnd: null, chapter: null },
  ],
}

const meta = {
  component: ManualImport,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: libraryHandlers },
} satisfies Meta<typeof ManualImport>

export default meta
type Story = StoryObj<typeof meta>

export const BrowseFailed: Story = {
  parameters: {
    msw: [
      http.get(api('/manualimport/browse'), () => HttpResponse.json({ error: 'Access to the path is denied.' }, { status: 500 })),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas }) => {
    const alert = await canvas.findByRole('alert')
    await expect(alert).toHaveTextContent('Access to the path is denied.')
  },
}

export const PlanCannotImport: Story = {
  args: { initialPath: listing.files[0].path },
  parameters: {
    msw: [
      http.get(api('/manualimport/browse'), () => HttpResponse.json(listing)),
      http.post(api('/manualimport/plan'), () =>
        HttpResponse.json({
          parsingFingerprint: 'x',
          path: listing.files[0].path,
          seriesId: librarySeries[0].id,
          seriesTitle: librarySeries[0].title,
          releaseName: '',
          files: [],
          error: 'No comic files were found here.',
          hasConflicts: false,
          newChapterCount: 0,
          replacedFileCount: 0,
          chapters: [],
        }),
      ),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByPlaceholderText('Import into series'))
    await userEvent.click(await body.findByRole('option', { name: librarySeries[0].displayTitle }))
    const alert = await canvas.findByRole('alert')
    await waitFor(() => expect(alert).toHaveTextContent('No comic files were found here.'))
  },
}
