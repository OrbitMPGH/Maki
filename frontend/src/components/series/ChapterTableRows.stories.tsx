import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { Table, VisuallyHidden } from '@mantine/core'
import { chaptersFor, fileQuality, progressFor } from '../../../.storybook/mocks/series'
import { hoursAgo } from '../../../.storybook/mocks/api'
import { seriesMsw } from '../../../.storybook/mocks/series'
import type { ChapterDto, QueueItemDto } from '../../api/types'
import type { AnimeSpan } from '../../lib/animeCoverage'
import {
  ChapterRow,
  ChapterRowSkeletons,
  ChapterSpanRow,
  ChapterVolumeRow,
  ChunkedRows,
  type ChapterRowActions,
  type ChapterVolumeRowActions,
} from './ChapterTableRows'

const chapters = chaptersFor(1, { missing: [4], specials: [3.5], upgradeable: 3, limit: 30 })
const progress = new Map(progressFor(1, chapters, 2).map((p) => [p.chapterId, p]))
const byNumber = (n: number): ChapterDto => chapters.find((c) => c.number === n)!

const actions: ChapterRowActions = {
  clickRow: fn(),
  toggleWanted: fn(),
  setRead: fn(),
  link: fn(),
  download: fn(),
  pickChapter: fn(),
  upgradeNow: fn(),
  setTrusted: fn(),
  deleteFile: fn(),
  saveOffline: fn(),
  removeOffline: fn(),
  openNotes: fn(),
  unreadUpTo: () => [],
  markRead: fn(),
  toggleSpanFold: fn(),
  setMarkerRef: fn(),
}

const queueItem = (status: string, overrides: Partial<QueueItemDto> = {}): QueueItemDto => ({
  id: 1,
  chapterId: 1,
  seriesId: 1,
  seriesTitle: 'Lanterns Over Kasumi',
  releaseTitle: null,
  chapterTitle: null,
  chapterVolume: null,
  chapterNumber: '5',
  sourceName: 'mangadex',
  status,
  pagesTotal: 24,
  pagesDone: 9,
  retryCount: 0,
  nextAttempt: null,
  errorKey: null,
  errorParams: null,
  errorMessage: null,
  queuedAt: hoursAgo(1),
  completedAt: null,
  origin: 'manual',
  upgrade: null,
  seriesCoverUrl: null,
  ...overrides,
})

type RowProps = ComponentProps<typeof ChapterRow>

const baseRow: RowProps = {
  chapter: byNumber(5),
  progress: undefined,
  queueItem: undefined,
  selectMode: false,
  selected: false,
  hasAnimeMarkers: false,
  markers: undefined,
  foldedSpans: undefined,
  spanForMarker: () => undefined,
  canEditMetadata: true,
  canDownload: true,
  canDelete: true,
  canFindBetterCopy: true,
  canSaveOffline: false,
  offline: undefined,
  offlineSaving: undefined,
  wantedPending: false,
  readPending: false,
  upgradePending: false,
  upgradingThis: false,
  fileOrigin: (name) => ({ label: name === 'import' ? 'Imported' : 'MangaDex', scraped: name !== 'import', hint: '' }),
  renderLabel: (label) => (typeof label === 'string' ? label : (label.message ?? '')),
  actions,
}

const meta = {
  component: ChapterRow,
  tags: ['ai-generated'],
  args: baseRow,
  parameters: { layout: 'fullscreen', msw: seriesMsw() },
  render: (args) => (
    <Table>
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Want</Table.Th>
          <Table.Th>Chapter</Table.Th>
          <Table.Th>Released</Table.Th>
          <Table.Th>Title</Table.Th>
          <Table.Th>Source</Table.Th>
          <Table.Th>Status</Table.Th>
          <Table.Th><VisuallyHidden>Actions</VisuallyHidden></Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        <ChapterRow {...args} />
      </Table.Tbody>
    </Table>
  ),
} satisfies Meta<typeof ChapterRow>

export default meta
type Story = StoryObj<typeof meta>

export const WithNotes: Story = {
  args: { noteCounts: { chapterId: byNumber(5).id, mine: 2, shared: 3, total: 4 } },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const name = /^Notes on .*Ch\. 5: 2 yours, 3 shared$/
    // Hovering mounts the tooltip, which replaces the button; click the one that stays.
    await userEvent.hover(await canvas.findByRole('button', { name }))
    await userEvent.click(await canvas.findByRole('button', { name }))
    // A wide screen opens the notes under the count; only a phone hands off to the bottom sheet.
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name })).toBeVisible()
    await expect(args.actions.openNotes).not.toHaveBeenCalled()
  },
}

export const Downloaded: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Ch\. 5/)).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Want .*Ch\. 5/ })).toBeChecked())
  },
}

export const ReadChapter: Story = {
  args: { chapter: byNumber(1), progress: progress.get(byNumber(1).id) },
}

export const InProgress: Story = {
  args: {
    chapter: byNumber(2),
    progress: { chapterId: byNumber(2).id, pageIndex: 11, pageCount: 24, completed: false, external: false, watched: false, unreadAt: null, updatedAt: hoursAgo(3) },
  },
}

export const WatchedFromAnime: Story = {
  args: {
    chapter: byNumber(2),
    progress: { chapterId: byNumber(2).id, pageIndex: 0, pageCount: 24, completed: true, external: false, watched: true, unreadAt: null, updatedAt: hoursAgo(3) },
  },
}

export const ReadInKavita: Story = {
  args: {
    chapter: byNumber(2),
    progress: { chapterId: byNumber(2).id, pageIndex: 0, pageCount: 0, completed: true, external: true, watched: false, unreadAt: null, updatedAt: hoursAgo(3) },
  },
}

export const MissingWanted: Story = {
  args: { chapter: byNumber(4) },
}

export const NotWanted: Story = {
  args: { chapter: { ...byNumber(6), wanted: false, hasFile: false, filePath: null, fileSourceName: null, fileQuality: null } },
}

export const Special: Story = {
  args: { chapter: byNumber(3.5) },
}

export const UpgradeAvailable: Story = {
  args: { chapter: { ...byNumber(1), fileQuality: fileQuality(11, { tier: 'aggregator', group: null, cutoffMet: false, score: 31 }) } },
}

export const ProtectedFile: Story = {
  args: { chapter: { ...byNumber(7), fileQuality: fileQuality(17, { trusted: true, cutoffMet: true, tier: 'official', group: null }) } },
}

export const InsideVolumeFile: Story = {
  args: { chapter: { ...byNumber(8), fileVolume: '1' } },
}

export const FileMissing: Story = {
  args: { chapter: { ...byNumber(8), fileVolume: '1', fileMissing: true } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('File missing')).toBeVisible()
    await expect(canvas.queryByText('Downloaded')).toBeNull()
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Want/ })).toBeEnabled())
  },
}

export const ImportedFile: Story = {
  args: { chapter: { ...byNumber(9), fileSourceName: 'import' } },
}

export const Queued: Story = {
  args: { chapter: byNumber(4), queueItem: queueItem('Queued') },
}

export const Downloading: Story = {
  args: { chapter: byNumber(4), queueItem: queueItem('Downloading') },
}

export const DownloadFailed: Story = {
  args: {
    chapter: byNumber(4),
    queueItem: queueItem('Failed', { errorMessage: 'The source returned a captcha page', retryCount: 3 }),
  },
}

export const SavedOffline: Story = {
  args: {
    canSaveOffline: true,
    offline: { userId: 1, chapterId: byNumber(5).id, seriesId: 1, pageVersion: 'v1', pageCount: 24, bytes: 21_000_000, savedAt: hoursAgo(5), reason: 'manual', state: 'saved' },
  },
}

export const SavingOffline: Story = {
  args: { canSaveOffline: true, offlineSaving: { done: 9, total: 24 } },
}

export const FileScheduledForDeletion: Story = {
  args: { chapter: { ...byNumber(1), fileDeleteDueAt: hoursAgo(-48) }, progress: progress.get(byNumber(1).id) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Removed in 2 days')).toBeInTheDocument()
    await userEvent.click(canvas.getByRole('button', { name: /More actions/ }))
    await waitFor(() => expect(document.body).toHaveTextContent('Delete file'))
    await expect(document.body).not.toHaveTextContent('Upgrade now')
  },
}

export const FileAutoRemoved: Story = {
  args: {
    chapter: {
      ...byNumber(1),
      wanted: false,
      hasFile: false,
      filePath: null,
      fileSourceName: null,
      fileQuality: null,
      fileRemovedAt: hoursAgo(30),
      fileAutoRemoved: true,
    },
    progress: progress.get(byNumber(1).id),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Auto-removed')).toBeInTheDocument()
    await expect(canvas.getByRole('switch', { name: /Want/ })).not.toBeChecked()
  },
}

export const DelistedWithFile: Story = {
  args: { chapter: { ...byNumber(5), delistedAt: hoursAgo(20) } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Delisted')).toBeInTheDocument()
    await expect(canvas.getByText('Downloaded')).toBeInTheDocument()
  },
}

export const DelistedMissing: Story = {
  args: {
    chapter: {
      ...byNumber(4),
      delistedAt: hoursAgo(20),
    },
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Delisted')).toBeInTheDocument()
    await expect(canvas.getByText('Not downloaded')).toBeInTheDocument()
  },
}

export const SelectModeSelected: Story = {
  args: { selectMode: true, selected: true },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByText(/Ch\. 5/))
    await waitFor(() => expect(args.actions.clickRow).toHaveBeenCalled())
  },
}

export const ReaderRow: Story = {
  args: { canEditMetadata: false, canDownload: false, canDelete: false, canFindBetterCopy: false },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Want .*Ch\. 5/ })).toBeDisabled())
  },
}

export const RowActionsMenu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const buttons = await canvas.findAllByRole('button')
    await userEvent.click(buttons[buttons.length - 1])
    await expect(await within(canvasElement.ownerDocument.body).findByRole('menu')).toBeInTheDocument()
  },
}

const season: AnimeSpan = { key: 's1', label: 'S1', from: 1, to: 6, openEnded: false, lane: 0 }

export const FoldedSeason: StoryObj<typeof ChapterSpanRow> = {
  render: () => (
    <Table>
      <Table.Tbody>
        <ChapterSpanRow
          span={season}
          rows={chapters.slice(0, 6)}
          readProgress={progress}
          hasAnimeMarkers
          readTracking
          canEditMetadata
          wantedPending={false}
          actions={{ applyWanted: fn(), applyReadState: fn(), selectChapters: fn(), togglePicks: fn(), toggleSpanFold: fn() }}
        />
      </Table.Tbody>
    </Table>
  ),
}

export const FoldedSeasonMixedWanted: StoryObj<typeof ChapterSpanRow> = {
  render: () => (
    <Table>
      <Table.Tbody>
        <ChapterSpanRow
          span={{ ...season, label: 'Film + OVA', openEnded: true }}
          rows={chapters.slice(0, 6).map((c, i) => ({ ...c, wanted: i % 2 === 0 }))}
          readProgress={new Map()}
          hasAnimeMarkers
          readTracking={false}
          canEditMetadata={false}
          wantedPending={false}
          actions={{ applyWanted: fn(), applyReadState: fn(), selectChapters: fn(), togglePicks: fn(), toggleSpanFold: fn() }}
        />
      </Table.Tbody>
    </Table>
  ),
}

const volumeActions = (): ChapterVolumeRowActions => ({
  applyWanted: fn(),
  applyReadState: fn(),
  download: fn(),
  selectChapters: fn(),
  togglePicks: fn(),
  toggleVolume: fn(),
})

const volumeStory = (
  group: { volume: number | null; chapters: ChapterDto[] },
  extra: Partial<ComponentProps<typeof ChapterVolumeRow>> = {},
): StoryObj<typeof ChapterVolumeRow> => ({
  render: () => (
    <Table>
      <Table.Tbody>
        <ChapterVolumeRow
          group={{ key: group.volume === null ? 'none' : `v${group.volume}`, ...group }}
          collapsed={false}
          readProgress={progress}
          queueStates={new Map()}
          seasons={[]}
          readTracking
          nameSpan={3}
          progressSpan={2}
          columnCount={7}
          gapBefore={false}
          canEditMetadata
          canDownload
          downloadDisabled={false}
          wantedPending={false}
          downloadPending={false}
          actions={volumeActions()}
          {...extra}
        />
      </Table.Tbody>
    </Table>
  ),
})

export const VolumeHeader = volumeStory({ volume: 1, chapters: chapters.slice(0, 9) })

export const VolumeHeaderCollapsed = volumeStory({ volume: 1, chapters: chapters.slice(0, 9) }, { collapsed: true })

/** Folded because it is finished: one line with its count. */
export const VolumeHeaderFinished = volumeStory(
  { volume: 1, chapters: chapters.slice(0, 9) },
  {
    collapsed: true,
    done: true,
    readProgress: new Map(progressFor(1, chapters.slice(0, 9).map((c) => ({ ...c, hasFile: true })), 9).map((p) => [p.chapterId, p])),
  },
)

export const VolumeHeaderMixedWantedAndMissing = volumeStory({
  volume: 2,
  chapters: chapters.slice(9, 18).map((c, i) => (i % 3 === 0 ? { ...c, wanted: false, hasFile: false } : c)),
})

export const VolumeHeaderQueueAndFileMissing = volumeStory(
  {
    volume: 3,
    chapters: chapters.slice(0, 8).map((c, i) =>
      i === 1
        ? { ...c, fileMissing: true }
        : i === 5
          ? { ...c, hasFile: false, fileRemovedAt: '2026-10-01T00:00:00Z' }
          : i >= 3 ? { ...c, hasFile: false } : c),
  },
  { queueStates: new Map([[chapters[3].id, 'active'], [chapters[4].id, 'failed'], [chapters[6].id, 'held']]) },
)

export const VolumeHeaderDownloadCountPlay: StoryObj<typeof ChapterVolumeRow> = {
  ...VolumeHeaderQueueAndFileMissing,
  play: async ({ canvas }) => {
    // Eight chapters: three on disk (one missing its file), one queued, one failed, one removed on
    // purpose, one held. Only the last is fetchable from the heading.
    await expect(await canvas.findByRole('button', { name: 'Download 1 missing chapter in Volume 3' })).toBeVisible()
    await waitFor(() => expect(canvas.getByText('1 queued')).toBeVisible())
    await waitFor(() => expect(canvas.getByText('1 removed')).toBeVisible())
  },
}

export const VolumeHeaderWithSeasons: StoryObj<typeof ChapterVolumeRow> = {
  ...volumeStory(
    { volume: 1, chapters: chapters.slice(0, 9) },
    {
      seasons: [
        season,
        { key: 'mv', label: 'Movie', from: 5, to: 7, openEnded: false },
        { key: 'ova', label: 'OVA', from: 3, to: 3, openEnded: false },
        { ...season, key: 's2', label: 'S2', from: 20, to: 30 },
      ],
      readProgress: new Map([...progress].map(([id, p], i) => [id, i === 0 ? { ...p, completed: true, watched: true } : p])),
    },
  ),
  play: async ({ canvas }) => {
    // S1, the movie and the one-chapter OVA cover chapters in this volume; S2 starts later and stays
    // off the heading.
    await expect(await canvas.findByText('S1')).toBeVisible()
    await waitFor(() => expect(canvas.getByText('Movie')).toBeVisible())
    await waitFor(() => expect(canvas.getByText('OVA')).toBeVisible())
    await waitFor(() => expect(canvas.queryByText('S2')).toBeNull())
    await waitFor(() => expect(canvas.getByText('1 watched')).toBeVisible())
  },
}

export const VolumeHeaderLong = volumeStory({ volume: 4, chapters: chaptersFor(1, { limit: 36 }) }, { gapBefore: true })

export const VolumeHeaderNoVolume = volumeStory({ volume: null, chapters: chapters.slice(24) })

export const VolumeHeaderReadOnly = volumeStory(
  { volume: 1, chapters: chapters.slice(0, 9) },
  { readTracking: false, canEditMetadata: false, canDownload: false },
)

export const VolumeHeaderPlay: StoryObj<typeof ChapterVolumeRow> = {
  ...volumeStory({ volume: 1, chapters: chapters.slice(0, 9) }),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Volume 1')).toBeVisible()
    await waitFor(() => expect(canvas.getByText('2 read')).toBeVisible())
    await userEvent.click(canvas.getByRole('button', { name: 'Collapse Volume 1' }))
    await userEvent.click(canvas.getByRole('button', { name: 'Actions for Volume 1' }))
    await expect(await within(canvas.getByRole('table').ownerDocument.body).findByRole('menuitem', { name: 'Mark read' })).toBeVisible()
  },
}

export const Skeletons: StoryObj<typeof ChapterRowSkeletons> = {
  render: () => (
    <Table>
      <Table.Tbody>
        <ChapterRowSkeletons count={6} />
      </Table.Tbody>
    </Table>
  ),
}

export const ChunkedFill: StoryObj<typeof ChunkedRows> = {
  render: () => (
    <Table>
      <Table.Tbody>
        <ChunkedRows rows={Array.from({ length: 250 }, (_, i) => i + 1)} chunk={100}>
          {(rows) => rows.map((n) => (
            <Table.Tr key={n}>
              <Table.Td>Row {n}</Table.Td>
            </Table.Tr>
          ))}
        </ChunkedRows>
      </Table.Tbody>
    </Table>
  ),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Row 250')).toBeVisible()
  },
}
