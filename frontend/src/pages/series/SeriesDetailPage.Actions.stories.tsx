import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, hoursAgo } from '../../../.storybook/mocks/api'
import {
  animeResume,
  chaptersFor,
  providerDetail,
  seriesDto,
  seriesMsw,
  torrentProposal,
} from '../../../.storybook/mocks/series'
import SeriesDetailPage from './SeriesDetailPage'
import type { QueueItemDto } from '../../api/types'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })

const meta = {
  title: 'Pages/SeriesDetailPage/Actions',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const SourceMatchPending: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json(seriesDto(5, { sourceMatchPending: true }))),
      http.get(api('/sourcemapping'), () => HttpResponse.json([])),
    ),
    ...at(5),
  },
}

export const NoSourcesLinked: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/sourcemapping'), () => HttpResponse.json([]))),
    ...at(5),
  },
}

export const ImportLinkPending: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id'), () => HttpResponse.json(seriesDto(8, { importLinkPending: true })))),
    ...at(8),
  },
}

export const WithAnimeAdaptation: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json(
          seriesDto(1, {
            hasAnime: true,
            animeName: 'Lanterns Over Kasumi',
            animeStart: 'Vol 1, Chap 1 (S1) / Vol 5, Chap 39 (S2)',
            animeEnd: 'Vol 5, Chap 38 (S1) / Vol 9, Chap 79 (S2)',
          }),
        ),
      ),
      http.get(api('/series/:id/anime-resume'), () => HttpResponse.json(animeResume)),
      http.get(api('/recommendations/detail/:id'), () => HttpResponse.json(providerDetail(1, { hasAnime: true }))),
    ),
    ...at(1),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Anime coverage')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /read ch\. 39/i })).toBeVisible()
  },
}

export const PendingTorrentProposal: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json(seriesDto(1, { pendingProposalId: 77 }))),
      http.get(api('/upgrades/proposals'), () => HttpResponse.json([torrentProposal(1)])),
    ),
    ...at(1, '?tab=chapters'),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Grab' })).toBeVisible()
  },
}

const torrentRow = (id: number, over: Partial<QueueItemDto>): QueueItemDto => ({
  id,
  chapterId: null,
  seriesId: 1,
  seriesTitle: '',
  releaseTitle: null,
  chapterTitle: null,
  chapterVolume: null,
  chapterNumber: null,
  sourceName: 'torrent:Nyaa Mirror',
  status: 'Downloading',
  pagesTotal: 100,
  pagesDone: 0,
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
  ...over,
})

/** Torrent grabs have no chapter row, so the page lists them under the hero on every tab. */
export const TorrentDownloads: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/queue'), () =>
        HttpResponse.json({
          items: [
            torrentRow(901, { releaseTitle: 'Series v01-v04 (2021) (Digital) (1r0n)', pagesDone: 42 }),
            torrentRow(902, { releaseTitle: 'Series v05 (2022) (Digital) (LuCaZ)', status: 'AwaitingImport', pagesDone: 100 }),
            torrentRow(903, {
              releaseTitle: 'Series v06 (2023) (Digital) (danke-Empire)',
              status: 'Failed',
              errorKey: 'error.download.torrentRemoved',
            }),
          ],
          total: 3,
          page: 1,
          pageSize: 200,
        }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Series v01-v04 (2021) (Digital) (1r0n)')).toBeVisible()
    await expect(await canvas.findByText('42%')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Review' })).toBeVisible()
    await expect(await canvas.findByText('The torrent is no longer in the download client')).toBeVisible()
  },
}

export const NumberingClash: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json(seriesDto(6, { numberingClash: 'comick|asurascans' }))),
    ),
    ...at(6),
  },
}

export const NumberingClashes: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json(seriesDto(6, { numberingClash: 'comick|weebcentral;comick|asurascans' })),
      ),
    ),
    ...at(6),
  },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByText('Sub-chapters')).length).toBeGreaterThan(0)
    await expect(canvas.getAllByText('Whole chapters').length).toBeGreaterThan(0)
    await expect(canvas.queryByText('comick')).not.toBeInTheDocument()
  },
}

export const DelistedChapters: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/chapter'), () =>
        HttpResponse.json(
          chaptersFor(6).map((c, i, all) => (i >= all.length - 2 ? { ...c, hasFile: true, delistedAt: hoursAgo(20) } : c)),
        ),
      ),
    ),
    ...at(6),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('2 downloaded chapters are no longer listed')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Show them' }))
    await waitFor(() => expect(canvas.getAllByText('Delisted', { selector: 'td *' })).toHaveLength(2))
  },
}

export const DelistedChaptersKept: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/chapter'), () =>
        HttpResponse.json(
          chaptersFor(6).map((c, i, all) => (i >= all.length - 2 ? { ...c, hasFile: true, delistedAt: hoursAgo(20) } : c)),
        ),
      ),
      http.post(api('/chapter/delisted/clear'), () => HttpResponse.json({ cleared: 2 })),
    ),
    ...at(6),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Keep them' }))
    await waitFor(() => expect(document.body).toHaveTextContent('Kept 2 chapters'))
  },
}

export const DownloadsInProgress: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json(seriesDto(3, { queuedCount: 4, downloadingCount: 2 }))),
    ),
    ...at(3),
  },
}
