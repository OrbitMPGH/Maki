import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getJson, hoursAgo, postJson } from '../../.storybook/mocks/api'
import { animeResume, chaptersFor, providerDetail, seriesDto, seriesMsw, torrentProposal } from '../../.storybook/mocks/series'
import { clickBtn, rolePlay, route, seeRole, seeText } from '../../.storybook/storyHelpers'
import SeriesDetailPage from './SeriesDetailPage'
import type { QueueItemDto } from '../api/types'

const at = (id: number, query = '') => route('/series/:id', [`/series/${id}${query}`])
const withSeries = (id: number, patch: Parameters<typeof seriesDto>[1], query = '', ...extra: Parameters<typeof seriesMsw>) => ({
  msw: seriesMsw(getJson('/series/:id', seriesDto(id, patch)), ...extra),
  ...at(id, query),
})
const delistedHandler = getJson('/chapter', () =>
  chaptersFor(6).map((c, i, all) => (i >= all.length - 2 ? { ...c, hasFile: true, delistedAt: hoursAgo(20) } : c)),
)

const meta = {
  title: 'Pages/SeriesDetailPage/Actions',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const SourceMatchPending: Story = { parameters: withSeries(5, { sourceMatchPending: true }, '', getJson('/sourcemapping', [])) }
export const NoSourcesLinked: Story = { parameters: { msw: seriesMsw(getJson('/sourcemapping', [])), ...at(5) } }
export const ImportLinkPending: Story = { parameters: withSeries(8, { importLinkPending: true }) }
export const NumberingClash: Story = { parameters: withSeries(6, { numberingClash: 'comick|asurascans' }) }
export const DownloadsInProgress: Story = { parameters: withSeries(3, { queuedCount: 4, downloadingCount: 2 }) }
export const PendingTorrentProposal: Story = {
  parameters: withSeries(1, { pendingProposalId: 77 }, '?tab=chapters', getJson('/upgrades/proposals', [torrentProposal(1)])),
  play: rolePlay('button', 'Grab'),
}

export const WithAnimeAdaptation: Story = {
  parameters: withSeries(
    1,
    { hasAnime: true, animeName: 'Lanterns Over Kasumi', animeStart: 'Vol 1, Chap 1 (S1) / Vol 5, Chap 39 (S2)', animeEnd: 'Vol 5, Chap 38 (S1) / Vol 9, Chap 79 (S2)' },
    '',
    getJson('/series/:id/anime-resume', animeResume),
    getJson('/recommendations/detail/:id', providerDetail(1, { hasAnime: true })),
  ),
  play: async ({ canvas }) => { await seeText(canvas, 'Anime coverage'); await seeRole(canvas, 'button', /read ch\. 39/i) },
}

const torrentRow = (id: number, over: Partial<QueueItemDto>): QueueItemDto => ({
  id, chapterId: null, seriesId: 1, seriesTitle: '', releaseTitle: null, chapterTitle: null, chapterVolume: null,
  chapterNumber: null, sourceName: 'torrent:Nyaa Mirror', status: 'Downloading', pagesTotal: 100, pagesDone: 0,
  retryCount: 0, nextAttempt: null, errorKey: null, errorParams: null, errorMessage: null, queuedAt: hoursAgo(1),
  completedAt: null, origin: 'manual', upgrade: null, seriesCoverUrl: null,
  ...over,
})

export const TorrentDownloads: Story = {
  parameters: {
    msw: seriesMsw(getJson('/queue', {
      items: [
        torrentRow(901, { releaseTitle: 'Series v01-v04 (2021) (Digital) (1r0n)', pagesDone: 42 }),
        torrentRow(902, { releaseTitle: 'Series v05 (2022) (Digital) (LuCaZ)', status: 'AwaitingImport', pagesDone: 100 }),
        torrentRow(903, { releaseTitle: 'Series v06 (2023) (Digital) (danke-Empire)', status: 'Failed', errorKey: 'error.download.torrentRemoved' }),
      ],
      total: 3, page: 1, pageSize: 200,
    })),
  },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Series v01-v04 (2021) (Digital) (1r0n)', '42%', 'The torrent is no longer in the download client')
    await seeRole(canvas, 'button', 'Review')
  },
}

export const NumberingClashes: Story = {
  parameters: withSeries(6, { numberingClash: 'comick|weebcentral;comick|asurascans' }),
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByText('Sub-chapters')).length).toBeGreaterThan(0)
    await expect(canvas.getAllByText('Whole chapters').length).toBeGreaterThan(0)
    await expect(canvas.queryByText('comick')).not.toBeInTheDocument()
  },
}

export const DelistedChapters: Story = {
  parameters: { msw: seriesMsw(delistedHandler), ...at(6) },
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '2 downloaded chapters are no longer listed')
    await clickBtn(canvas, userEvent, 'Show them')
    await waitFor(() => expect(canvas.getAllByText('Delisted')).toHaveLength(2))
  },
}

export const DelistedChaptersKept: Story = {
  parameters: { msw: seriesMsw(delistedHandler, postJson('/chapter/delisted/clear', { cleared: 2 })), ...at(6) },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Keep them')
    await waitFor(() => expect(document.body).toHaveTextContent('Kept 2 chapters'))
  },
}
