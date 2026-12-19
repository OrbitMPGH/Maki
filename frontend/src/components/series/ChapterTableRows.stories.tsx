import type { ComponentProps, ReactNode } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { Table, VisuallyHidden } from '@mantine/core'
import { hoursAgo } from '../../../.storybook/mocks/api'
import { chaptersFor, fileQuality, progressFor, seriesMsw } from '../../../.storybook/mocks/series'
import { bodyOf, clickBtn, isChecked, isDisabled, isEnabled, noText, seeRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto, QueueItemDto } from '../../api/types'
import type { AnimeSpan } from '../../lib/animeCoverage'
import { ChapterRow, ChapterRowSkeletons, ChapterSpanRow, ChapterVolumeRow, ChunkedRows, type ChapterRowActions, type ChapterVolumeRowActions } from './ChapterTableRows'

const chapters = chaptersFor(1, { missing: [4], specials: [3.5], upgradeable: 3, limit: 30 })
const progress = new Map(progressFor(1, chapters, 2).map((p) => [p.chapterId, p]))
const ch = (n: number, patch?: Partial<ChapterDto>): ChapterDto => ({ ...chapters.find((c) => c.number === n)!, ...patch })
const noFile: Partial<ChapterDto> = { wanted: false, hasFile: false, filePath: null, fileSourceName: null, fileQuality: null }
const prog = (n: number, patch: Partial<ChapterProgressDto>): ChapterProgressDto => ({
  chapterId: ch(n).id, pageIndex: 0, pageCount: 24, completed: true, external: false, watched: false, unreadAt: null, updatedAt: hoursAgo(3), ...patch,
})
const queueItem = (status: string, overrides: Partial<QueueItemDto> = {}): QueueItemDto => ({
  id: 1, chapterId: 1, seriesId: 1, seriesTitle: 'Lanterns Over Kasumi', releaseTitle: null, chapterTitle: null, chapterVolume: null,
  chapterNumber: '5', sourceName: 'mangadex', status, pagesTotal: 24, pagesDone: 9, retryCount: 0, nextAttempt: null, errorKey: null,
  errorParams: null, errorMessage: null, queuedAt: hoursAgo(1), completedAt: null, origin: 'manual', upgrade: null, seriesCoverUrl: null, ...overrides,
})
const actions: ChapterRowActions = {
  clickRow: fn(), toggleWanted: fn(), setRead: fn(), link: fn(), download: fn(), pickChapter: fn(), upgradeNow: fn(),
  setTrusted: fn(), deleteFile: fn(), saveOffline: fn(), removeOffline: fn(), openNotes: fn(), toggleSpanFold: fn(), setMarkerRef: fn(),
}
type RowProps = ComponentProps<typeof ChapterRow>
const baseRow: RowProps = {
  chapter: ch(5), progress: undefined, queueItem: undefined, selectMode: false, selected: false, hasAnimeMarkers: false, markers: undefined,
  foldedSpans: undefined, spanForMarker: () => undefined, canEditMetadata: true, canDownload: true, canDelete: true, canFindBetterCopy: true,
  canSaveOffline: false, offline: undefined, offlineSaving: undefined, wantedPending: false, readPending: false, upgradePending: false,
  upgradingThis: false, fileOrigin: (name) => ({ label: name === 'import' ? 'Imported' : 'MangaDex', scraped: name !== 'import', hint: '' }),
  renderLabel: (label) => (typeof label === 'string' ? label : (label.message ?? '')), actions,
}
const tableOf = (body: ReactNode) => <Table><Table.Tbody>{body}</Table.Tbody></Table>

const meta = {
  component: ChapterRow,
  tags: ['ai-generated'],
  args: baseRow,
  parameters: { layout: 'fullscreen', msw: seriesMsw() },
  render: (args) => (
    <Table>
      <Table.Thead><Table.Tr>{['Want', 'Chapter', 'Released', 'Title', 'Source', 'Status'].map((h) => <Table.Th key={h}>{h}</Table.Th>)}<Table.Th><VisuallyHidden>Actions</VisuallyHidden></Table.Th></Table.Tr></Table.Thead>
      <Table.Tbody><ChapterRow {...args} /></Table.Tbody>
    </Table>
  ),
} satisfies Meta<typeof ChapterRow>
export default meta

type Story = StoryObj<typeof meta>
const row = (args: Partial<RowProps>, play?: Story['play']): Story => (play ? { args, play } : { args })
const chRow = (n: number, patch?: Partial<ChapterDto>, extra?: Partial<RowProps>, play?: Story['play']): Story => row({ chapter: ch(n, patch), ...extra }, play)
const delisted = (n: number, status: string) => chRow(n, { delistedAt: hoursAgo(20) }, undefined, async ({ canvas }) => {
  await expect(await canvas.findByText('Delisted')).toBeInTheDocument()
  await expect(canvas.getByText(status)).toBeInTheDocument()
})

export const WithNotes: Story = row({ noteCounts: { chapterId: ch(5).id, mine: 2, shared: 3, total: 4 } }, async ({ args, canvas, canvasElement, userEvent }) => {
  const name = /^Notes on .*Ch\. 5: 2 yours, 3 shared$/
  await userEvent.hover(await canvas.findByRole('button', { name }))
  await clickBtn(canvas, userEvent, name)
  await seeRole(bodyOf(canvasElement), 'dialog', name)
  await expect(args.actions.openNotes).not.toHaveBeenCalled()
})
export const Downloaded: Story = { play: async ({ canvas }) => { await seeText(canvas, /Ch\. 5/); await isChecked(canvas, 'switch', /Want .*Ch\. 5/) } }
export const ReadChapter = chRow(1, undefined, { progress: progress.get(ch(1).id) })
export const InProgress = chRow(2, undefined, { progress: prog(2, { pageIndex: 11, completed: false }) })
export const WatchedFromAnime = chRow(2, undefined, { progress: prog(2, { watched: true }) })
export const ReadInKavita = chRow(2, undefined, { progress: prog(2, { pageCount: 0, external: true }) })
export const MissingWanted = chRow(4)
export const NotWanted = chRow(6, noFile)
export const Special = chRow(3.5)
export const UpgradeAvailable = chRow(1, { fileQuality: fileQuality(11, { tier: 'aggregator', group: null, cutoffMet: false, score: 31 }) })
export const ProtectedFile = chRow(7, { fileQuality: fileQuality(17, { trusted: true, cutoffMet: true, tier: 'official', group: null }) })
export const InsideVolumeFile = chRow(8, { fileVolume: '1' })
export const FileMissing = chRow(8, { fileVolume: '1', fileMissing: true }, undefined, async ({ canvas }) => {
  await seeText(canvas, 'File missing'); await noText(canvas, 'Downloaded'); await isEnabled(canvas, 'switch', /Want/)
})
export const ImportedFile = chRow(9, { fileSourceName: 'import' })
export const Queued = chRow(4, undefined, { queueItem: queueItem('Queued') })
export const Downloading = chRow(4, undefined, { queueItem: queueItem('Downloading') })
export const DownloadFailed = chRow(4, undefined, { queueItem: queueItem('Failed', { errorMessage: 'The source returned a captcha page', retryCount: 3 }) })
export const SavedOffline = row({ canSaveOffline: true, offline: { userId: 1, chapterId: ch(5).id, seriesId: 1, pageVersion: 'v1', pageCount: 24, bytes: 21_000_000, savedAt: hoursAgo(5), reason: 'manual', state: 'saved' } })
export const SavingOffline = row({ canSaveOffline: true, offlineSaving: { done: 9, total: 24 } })
export const FileScheduledForDeletion = chRow(1, { fileDeleteDueAt: hoursAgo(-48) }, { progress: progress.get(ch(1).id) }, async ({ canvas, userEvent }) => {
  await expect(await canvas.findByText('Removed in 2 days')).toBeInTheDocument()
  await clickBtn(canvas, userEvent, /More actions/)
  await waitFor(() => expect(document.body).toHaveTextContent('Delete file'))
  await expect(document.body).not.toHaveTextContent('Upgrade now')
})
export const FileAutoRemoved = chRow(1, { ...noFile, fileRemovedAt: hoursAgo(30), fileAutoRemoved: true }, { progress: progress.get(ch(1).id) }, async ({ canvas }) => {
  await expect(await canvas.findByText('Auto-removed')).toBeInTheDocument()
  await isChecked(canvas, 'switch', /Want/, false)
})
export const DelistedWithFile = delisted(5, 'Downloaded')
export const DelistedMissing = delisted(4, 'Not downloaded')
export const SelectModeSelected = row({ selectMode: true, selected: true }, async ({ args, canvas, userEvent }) => {
  await userEvent.click(await canvas.findByText(/Ch\. 5/))
  await waitFor(() => expect(args.actions.clickRow).toHaveBeenCalled())
})
export const ReaderRow = row({ canEditMetadata: false, canDownload: false, canDelete: false, canFindBetterCopy: false }, async ({ canvas }) => {
  await isDisabled(canvas, 'switch', /Want .*Ch\. 5/)
})
export const RowActionsMenu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const buttons = await canvas.findAllByRole('button')
    await userEvent.click(buttons[buttons.length - 1])
    await expect(await bodyOf(canvasElement).findByRole('menu')).toBeInTheDocument()
  },
}

const season: AnimeSpan = { key: 's1', label: 'S1', from: 1, to: 6, openEnded: false, lane: 0 }
const spanStory = (extra: Partial<ComponentProps<typeof ChapterSpanRow>> = {}): StoryObj<typeof ChapterSpanRow> => ({
  render: () => tableOf(<ChapterSpanRow span={season} rows={chapters.slice(0, 6)} readProgress={progress} hasAnimeMarkers readTracking canEditMetadata wantedPending={false} actions={{ applyWanted: fn(), applyReadState: fn(), selectChapters: fn(), toggleSpanFold: fn() }} {...extra} />),
})
export const FoldedSeason = spanStory()
export const FoldedSeasonMixedWanted = spanStory({
  span: { ...season, label: 'Film + OVA', openEnded: true }, rows: chapters.slice(0, 6).map((c, i) => ({ ...c, wanted: i % 2 === 0 })),
  readProgress: new Map(), readTracking: false, canEditMetadata: false,
})

const volActions = (): ChapterVolumeRowActions => ({ applyWanted: fn(), applyReadState: fn(), download: fn(), selectChapters: fn(), toggleVolume: fn() })
const volumeStory = (group: { volume: number | null; chapters: ChapterDto[] }, extra: Partial<ComponentProps<typeof ChapterVolumeRow>> = {}, play?: StoryObj<typeof ChapterVolumeRow>['play']): StoryObj<typeof ChapterVolumeRow> => ({
  render: () => tableOf(
    <ChapterVolumeRow
      group={{ key: group.volume === null ? 'none' : `v${group.volume}`, ...group }} collapsed={false} readProgress={progress} queueStates={new Map()}
      seasons={[]} readTracking nameSpan={3} progressSpan={2} columnCount={7} gapBefore={false} canEditMetadata canDownload downloadDisabled={false}
      wantedPending={false} downloadPending={false} actions={volActions()} {...extra}
    />,
  ),
  ...(play ? { play } : {}),
})
const vol1 = { volume: 1, chapters: chapters.slice(0, 9) }
export const VolumeHeader = volumeStory(vol1)
export const VolumeHeaderCollapsed = volumeStory(vol1, { collapsed: true })
export const VolumeHeaderMixedWantedAndMissing = volumeStory({ volume: 2, chapters: chapters.slice(9, 18).map((c, i) => (i % 3 === 0 ? { ...c, wanted: false, hasFile: false } : c)) })
export const VolumeHeaderQueueAndFileMissing = volumeStory(
  { volume: 3, chapters: chapters.slice(0, 8).map((c, i) => i === 1 ? { ...c, fileMissing: true } : i === 5 ? { ...c, hasFile: false, fileRemovedAt: '2026-10-01T00:00:00Z' } : i >= 3 ? { ...c, hasFile: false } : c) },
  { queueStates: new Map([[chapters[3].id, 'active'], [chapters[4].id, 'failed'], [chapters[6].id, 'held']]) },
)
export const VolumeHeaderDownloadCountPlay: StoryObj<typeof ChapterVolumeRow> = {
  ...VolumeHeaderQueueAndFileMissing,
  play: async ({ canvas }) => { await seeRole(canvas, 'button', 'Download 1 missing chapter in Volume 3'); await seeText(canvas, '1 queued', '1 removed') },
}
export const VolumeHeaderWithSeasons = volumeStory(vol1, {
  seasons: [season, { key: 'mv', label: 'Movie', from: 5, to: 7, openEnded: false }, { key: 'ova', label: 'OVA', from: 3, to: 3, openEnded: false }, { ...season, key: 's2', label: 'S2', from: 20, to: 30 }],
  readProgress: new Map([...progress].map(([id, p], i) => [id, i === 0 ? { ...p, completed: true, watched: true } : p])),
}, async ({ canvas }) => { await seeText(canvas, 'S1', 'Movie', 'OVA', '1 watched'); await noText(canvas, 'S2') })
export const VolumeHeaderLong = volumeStory({ volume: 4, chapters: chaptersFor(1, { limit: 36 }) }, { gapBefore: true })
export const VolumeHeaderNoVolume = volumeStory({ volume: null, chapters: chapters.slice(24) })
export const VolumeHeaderReadOnly = volumeStory(vol1, { readTracking: false, canEditMetadata: false, canDownload: false })
export const VolumeHeaderPlay = volumeStory(vol1, {}, async ({ canvas, canvasElement, userEvent }) => {
  await seeText(canvas, 'Volume 1', '2 read')
  await clickBtn(canvas, userEvent, 'Collapse Volume 1')
  await clickBtn(canvas, userEvent, 'Actions for Volume 1')
  await seeRole(bodyOf(canvasElement), 'menuitem', 'Mark read')
})
export const Skeletons: StoryObj<typeof ChapterRowSkeletons> = { render: () => tableOf(<ChapterRowSkeletons count={6} />) }
export const ChunkedFill: StoryObj<typeof ChunkedRows> = {
  render: () => tableOf(<ChunkedRows rows={Array.from({ length: 250 }, (_, i) => i + 1)} chunk={100}>{(rows) => rows.map((n) => <Table.Tr key={n}><Table.Td>Row {n}</Table.Td></Table.Tr>)}</ChunkedRows>),
  play: textPlay('Row 250'),
}
