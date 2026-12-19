import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { failApi, getJson, postJson } from '../../../.storybook/mocks/api'
import { ANIME_PROVIDER_ID, catalogueItem, detailFor, discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { librarySeries } from '../../../.storybook/mocks/home/fixtures'
import { bodyOf, clickBtn, clickRole, isEnabled, noRole, rolePlay, seeRole, seeRoles, seeText, textPlay, withMaxWidth } from '../../../.storybook/storyHelpers'
import { DiscoverLibraryRail } from './DiscoverLibraryRail'

const item = catalogueItem(0)
const archivedSeries = () =>
  getJson('/series', librarySeries.map((s) => (s.id === 1 ? { ...s, archivedAt: '2026-10-07T09:00:00Z', archivedByUserId: 1 } : s)))
const makeRequest = (overrides: Record<string, unknown>) => ({
  id: 700, kind: 'NewSeries', status: 'Pending', userId: 2, requestedBy: 'reader', metadataProviderId: item.providerId,
  seriesId: null, title: item.title, coverUrl: null, year: 2023, chapterStart: null, chapterEnd: null, note: null,
  created: '2026-10-18T09:00:00Z', resolvedAt: null, resolvedBy: null, resolutionNote: null, queuedCount: null,
  editedAt: null, editedBy: null, originalChapterStart: null, originalChapterEnd: null, ...overrides,
})

const meta = {
  component: DiscoverLibraryRail, tags: ['ai-generated'], beforeEach: resetTabState,
  args: {
    item, detail: detailFor(item.providerId), inLibrarySeriesId: null, onClose: fn(), addedFrom: 'recommendation',
    rootFolders: [
      { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
      { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
    ],
  },
  decorators: [withMaxWidth(340)], parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof DiscoverLibraryRail>
export default meta
type Story = StoryObj<typeof meta>

export const AdminAdd: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Add to library')
    await seeText(bodyOf(canvasElement), /Added The Salt Cartographer/)
  },
}
export const RoutedByRule: Story = {
  parameters: { msw: discoverPage(getJson('/rootfolder/route', { rootFolderId: 2, ruleId: 1 })) },
  play: async ({ canvas }) => { await waitFor(async () => expect(await canvas.findByRole('button', { name: /^Folder/ })).toHaveTextContent('/library/manhwa')) },
}
export const ChangeSettingsBeforeAdding: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /^Incognito/)
    await clickRole(canvas, userEvent, 'radio', /^Full/)
    await seeRole(canvas, 'button', /^Incognito.*Full/)
    await clickBtn(canvas, userEvent, /^Automation/)
    await seeText(canvas, 'Monitor')
    await clickBtn(canvas, userEvent, /^Quality profile/)
    await expect(await canvas.findByRole('radio', { name: /^Instance default/ })).toHaveAttribute('aria-checked', 'true')
    await clickBtn(canvas, userEvent, /Back/)
    await seeText(canvas, 'Monitor')
  },
}
export const AddFails: Story = {
  parameters: { msw: discoverPage(failApi('post', '/series', 409, 'That series is already in the library')) },
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Add to library'); await isEnabled(canvas, 'button', 'Add to library') },
}
export const InLibrary: Story = { args: { inLibrarySeriesId: 1 }, play: rolePlay('button', 'View in library') }
export const InLibraryArchived: Story = {
  args: { inLibrarySeriesId: 1 }, parameters: { msw: discoverPage(archivedSeries()) },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Archived')
    await seeRoles(canvas, 'button', 'Restore', 'View series')
    await noRole(canvas, 'button', 'View in library')
  },
}
export const AddRunsIntoArchivedCopy: Story = {
  parameters: {
    msw: discoverPage(
      postJson('/series', { code: 'error.series.archivedExists', error: 'This series is archived. Restore it instead.', seriesId: 1 }, 409),
      archivedSeries(),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Add to library')
    await seeText(canvas, 'Archived')
    await seeRole(canvas, 'button', 'Restore')
    await noRole(canvas, 'button', 'Add to library')
  },
}
export const WithAnimeWatched: Story = { args: { item: catalogueItem(6), detail: detailFor(ANIME_PROVIDER_ID) }, play: textPlay('Mark ch. 1 to 22 watched') }
export const NoRootFolderGranted: Story = { args: { rootFolders: [] }, parameters: { auth: 'reader', msw: discoverPage() } }
export const ReaderRequest: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, 'Ask for this')
    await userEvent.type(await canvas.findByLabelText('Note (optional)'), 'Would love this one')
    await clickBtn(canvas, userEvent, 'Request series')
    await seeText(bodyOf(canvasElement), /Requested The Salt Cartographer/)
  },
}
export const AlreadyRequested: Story = {
  parameters: { auth: 'reader', msw: discoverPage(getJson('/requests', [makeRequest({})])) },
  play: textPlay('Requested'),
}
export const RequestRejected: Story = {
  parameters: {
    auth: 'reader',
    msw: discoverPage(getJson('/requests', [makeRequest({
      id: 690, status: 'Rejected', created: '2026-10-10T09:00:00Z',
      resolvedAt: '2026-10-11T09:00:00Z', resolvedBy: 'maki', resolutionNote: 'Already covered by another source',
    })])),
  },
  play: textPlay(/Your last request was rejected/),
}
