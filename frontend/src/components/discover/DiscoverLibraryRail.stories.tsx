import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../../.storybook/mocks/api'
import {
  ANIME_PROVIDER_ID,
  catalogueItem,
  detailFor,
  discoverPage,
  resetTabState,
} from '../../../.storybook/mocks/discover'
import { librarySeries } from '../../../.storybook/mocks/home/fixtures'
import type { MangaBakaDetail, RecommendationItem } from '../../api/hooks'
import type { RootFolder } from '../../api/types'
import { DiscoverLibraryRail } from './DiscoverLibraryRail'
import { followedAdds } from './followAdds'
import { useAddToLibrary } from './useAddToLibrary'

const item = catalogueItem(0)

/** The panel with the add flow the window gives it. */
function PanelInWindow({
  item,
  detail,
  onClose,
  ...options
}: {
  item: RecommendationItem
  detail: MangaBakaDetail | undefined
  inLibrarySeriesId: number | null
  rootFolders: RootFolder[]
  addedFrom: 'recommendation' | 'library'
  onClose: () => void
}) {
  return <DiscoverLibraryRail item={item} detail={detail} add={useAddToLibrary(item, detail, options)} onClose={onClose} />
}

const meta = {
  component: PanelInWindow,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: {
    item,
    detail: detailFor(item.providerId),
    inLibrarySeriesId: null,
    rootFolders: [
      { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
      { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
    ],
    onClose: fn(),
    addedFrom: 'recommendation',
  },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 340 }}>
        <Story />
      </div>
    ),
  ],
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof PanelInWindow>

export default meta
type Story = StoryObj<typeof meta>

export const AdminAdd: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add to library' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText(/Added The Salt Cartographer/)).toBeVisible()
  },
}

/** The chapter that came in while the window was open: the way to it stands above the way to the series. */
export const FirstChapterReady: Story = {
  beforeEach: () => followedAdds.clear(),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add to library' }))
    await canvas.findByRole('button', { name: 'Go to series' })
    const [added] = followedAdds.all()
    followedAdds.landed(added.seriesId, { id: 101, number: '1', title: null })
    await expect(await canvas.findByRole('button', { name: 'Read Ch. 1' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Go to series' })).toBeVisible()
  },
}

/** A root folder rule sends this series to the manhwa folder, so the form opens on it. */
export const RoutedByRule: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/rootfolder/route'), () => HttpResponse.json({ rootFolderId: 2, ruleId: 1 }))),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await waitFor(async () =>
      expect(await canvas.findByRole('button', { name: /^Folder/ })).toHaveTextContent('/library/manhwa'),
    )
  },
}

/** The settings are a drill panel: a row opens its page, a pick returns to the first page with it shown. */
export const ChangeSettingsBeforeAdding: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Incognito/ }))
    await userEvent.click(await canvas.findByRole('radio', { name: /^Full/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Incognito.*Full/ })).toBeVisible())
    await userEvent.click(canvas.getByRole('button', { name: /^Automation/ }))
    await waitFor(() => expect(canvas.getByText('Monitor')).toBeVisible())
    await userEvent.click(await canvas.findByRole('button', { name: /^Quality profile/ }))
    await expect(await canvas.findByRole('radio', { name: /^Instance default/ })).toHaveAttribute('aria-checked', 'true')
    await userEvent.click(canvas.getByRole('button', { name: /Back/ }))
    await waitFor(() => expect(canvas.getByText('Monitor')).toBeVisible())
  },
}

export const AddFails: Story = {
  parameters: {
    msw: discoverPage(http.post(api('/series'), () => failWith(409, 'That series is already in the library'))),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add to library' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Add to library' })).toBeEnabled())
  },
}

export const InLibrary: Story = {
  args: { inLibrarySeriesId: 1 },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'View in library' })).toBeVisible()
  },
}

export const InLibraryArchived: Story = {
  args: { inLibrarySeriesId: 1 },
  parameters: {
    msw: discoverPage(
      http.get(api('/series'), () =>
        HttpResponse.json(
          librarySeries.map((s) => (s.id === 1 ? { ...s, archivedAt: '2026-10-07T09:00:00Z', archivedByUserId: 1 } : s)),
        ),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Archived')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Restore' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'View series' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'View in library' })).toBeNull()
  },
}

export const AddRunsIntoArchivedCopy: Story = {
  parameters: {
    msw: discoverPage(
      http.post(api('/series'), () =>
        HttpResponse.json(
          { code: 'error.series.archivedExists', error: 'This series is archived. Restore it instead.', seriesId: 1 },
          { status: 409 },
        ),
      ),
      http.get(api('/series'), () =>
        HttpResponse.json(
          librarySeries.map((s) => (s.id === 1 ? { ...s, archivedAt: '2026-10-07T09:00:00Z', archivedByUserId: 1 } : s)),
        ),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add to library' }))
    await expect(await canvas.findByText('Archived')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Restore' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Add to library' })).toBeNull()
  },
}

export const WithAnimeWatched: Story = {
  args: { item: catalogueItem(6), detail: detailFor(ANIME_PROVIDER_ID) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Mark ch. 1 to 22 watched')).toBeVisible()
  },
}

export const NoRootFolderGranted: Story = {
  args: { rootFolders: [] },
  parameters: { auth: 'reader', msw: discoverPage() },
}

export const ReaderRequest: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Ask for this')).toBeVisible()
    await userEvent.type(await canvas.findByLabelText('Note (optional)'), 'Would love this one')
    await userEvent.click(await canvas.findByRole('button', { name: 'Request series' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText(/Requested The Salt Cartographer/)).toBeVisible()
  },
}

export const AlreadyRequested: Story = {
  parameters: {
    auth: 'reader',
    msw: discoverPage(
      http.get(api('/requests'), () =>
        HttpResponse.json([
          {
            id: 700,
            kind: 'NewSeries',
            status: 'Pending',
            userId: 2,
            requestedBy: 'reader',
            metadataProviderId: item.providerId,
            seriesId: null,
            title: item.title,
            coverUrl: null,
            year: 2023,
            chapterStart: null,
            chapterEnd: null,
            note: null,
            created: '2026-10-18T09:00:00Z',
            resolvedAt: null,
            resolvedBy: null,
            resolutionNote: null,
            queuedCount: null,
            editedAt: null,
            editedBy: null,
            originalChapterStart: null,
            originalChapterEnd: null,
          },
        ]),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Requested')).toBeVisible()
  },
}

export const RequestRejected: Story = {
  parameters: {
    auth: 'reader',
    msw: discoverPage(
      http.get(api('/requests'), () =>
        HttpResponse.json([
          {
            id: 690,
            kind: 'NewSeries',
            status: 'Rejected',
            userId: 2,
            requestedBy: 'reader',
            metadataProviderId: item.providerId,
            seriesId: null,
            title: item.title,
            coverUrl: null,
            year: 2023,
            chapterStart: null,
            chapterEnd: null,
            note: null,
            created: '2026-10-10T09:00:00Z',
            resolvedAt: '2026-10-11T09:00:00Z',
            resolvedBy: 'maki',
            resolutionNote: 'Already covered by another source',
            queuedCount: null,
            editedAt: null,
            editedBy: null,
            originalChapterStart: null,
            originalChapterEnd: null,
          },
        ]),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Your last request was rejected/)).toBeVisible()
  },
}

export const SomeoneAskedForThis: Story = {
  parameters: {
    auth: 'reader',
    msw: discoverPage(
      http.get(api('/requests/asked'), () =>
        HttpResponse.json([{ providerId: item.providerId, asked: '2026-10-17T09:00:00Z' }]),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Someone here asked for this')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Request series' })).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: 'Ask for some chapters only' }))
    await expect(await canvas.findByRole('button', { name: 'Request series' })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Back' }))
    await expect(await canvas.findByRole('button', { name: 'Me too' })).toBeVisible()
  },
}
