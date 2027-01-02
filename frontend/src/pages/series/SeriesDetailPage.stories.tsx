import { useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, neverResolve } from '../../../.storybook/mocks/api'
import {
  archivePreview,
  archivedSeriesDto,
  hintedSeriesDto,
  seriesFor,
  seriesMsw,
} from '../../../.storybook/mocks/series'
import { SERIES_LIST_KEY } from '../../api/hooks'
import SeriesDetailPage from './SeriesDetailPage'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })

const meta = {
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const Ongoing: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })).toBeVisible()
    await expect(await canvas.findByText('Synopsis')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('tab', { name: /details/i })).toHaveAttribute('aria-selected', 'true'))
    await expect(await canvas.findByRole('heading', { name: 'Sources' })).toBeVisible()
  },
}

/** Opened from the library, whose row has the title and the cover but not where the reader is. */
export const WaitsForMoreThanTheLibraryRow: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id'), () => neverResolve())) },
  decorators: [
    (Story) => {
      const client = useQueryClient()
      useState(() => client.setQueryData(SERIES_LIST_KEY, [seriesFor(1)]))
      return <Story />
    },
  ],
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.series-hero')).not.toBeNull())
    await new Promise((done) => setTimeout(done, 300))
    const actions = canvasElement.querySelector('.series-hero-actions')!
    await expect(actions.querySelectorAll('.mantine-Skeleton-root')).toHaveLength(2)
    await expect(actions.querySelectorAll('a, button')).toHaveLength(0)
    // What the row does know is there at once.
    await expect(canvas.getByRole('tab', { name: /Details/ })).toBeVisible()
  },
}

export const YourReading: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Your reading' })).toBeVisible()
    await expect(canvas.getByText('11h 44m')).toBeVisible()
  },
}

/** Read in another app: the built-in reader recorded no time, so there is no panel at all. */
export const NoReadingTimeRecorded: Story = {
  parameters: at(2),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Metadata' })).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Your reading' })).toBeNull()
  },
}

export const Completed: Story = {
  parameters: at(2),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: /The Ninth Kitchen/ })).toBeVisible()
    await expect(canvas.queryByText(/You've finished this/)).toBeNull()
  },
}

/** Completed and finished by every reader: a quiet line offers the archive and opens the same dialog as the menu. */
export const FinishedArchiveHint: Story = {
  parameters: { ...at(2), msw: seriesMsw(http.get(api('/series/:id'), () => HttpResponse.json(hintedSeriesDto(2)))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText("You've finished this. Archive it?")).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Archive' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(within(dialog).getByRole('button', { name: 'Archive' })).toBeVisible()
  },
}

let rated: number | null = null

/** Finished but unrated: the rate hint comes first, and rating from it hands the line over to the archive offer. */
export const FinishedRateHint: Story = {
  beforeEach: () => {
    rated = null
  },
  parameters: {
    ...at(2),
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json({ ...hintedSeriesDto(2), rating: rated, rateHintEligible: rated == null }),
      ),
      http.put(api('/series/:id/rating'), async ({ request }) => {
        rated = ((await request.json()) as { rating: number | null }).rating
        return HttpResponse.json({ rating: rated })
      }),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText("You've finished this. How was it?")).toBeVisible()
    await expect(canvas.queryByText("You've finished this. Archive it?")).toBeNull()
    const words = canvas.getByRole('group', { name: 'Rate this series' })
    await userEvent.click(within(words).getByRole('button', { name: 'Very good 8' }))
    await waitFor(() => expect(rated).toBe(8))
    await expect(await canvas.findByText("You've finished this. Archive it?")).toBeVisible()
    // Undo in the toast puts the empty rating back.
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(rated).toBeNull())
  },
}

let soFarRated: number | null = null

/** A final rating clears a finished series' "so far" score, which cannot come back, so its toast offers no Undo. */
export const FinishedSoFarRatedWithoutUndo: Story = {
  beforeEach: () => {
    soFarRated = null
  },
  parameters: {
    ...at(2),
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json({
          ...hintedSeriesDto(2),
          rating: soFarRated,
          provisionalRating: soFarRated == null ? 6.5 : null,
          rateHintEligible: soFarRated == null,
        }),
      ),
      http.put(api('/series/:id/rating'), async ({ request }) => {
        soFarRated = ((await request.json()) as { rating: number | null }).rating
        return HttpResponse.json({ rating: soFarRated })
      }),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const scores = await canvas.findByRole('group', { name: 'Rate this series' })
    await userEvent.click(within(scores).getByRole('button', { name: 'Very good 8' }))
    await waitFor(() => expect(soFarRated).toBe(8))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Rated 8/10')).toBeVisible()
    await expect(body.queryByRole('button', { name: 'Undo' })).toBeNull()
  },
}

let hintDismissed = false

/** Dismissing posts once and the line goes away on the refetch. */
export const FinishedArchiveHintDismissed: Story = {
  beforeEach: () => {
    hintDismissed = false
  },
  parameters: {
    ...at(2),
    msw: seriesMsw(
      http.get(api('/series/:id'), () => HttpResponse.json({ ...hintedSeriesDto(2), archiveHintEligible: !hintDismissed })),
      http.post(api('/series/:id/archive-hint/dismiss'), () => {
        hintDismissed = true
        return new HttpResponse(null, { status: 204 })
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Dismiss' }))
    await waitFor(() => expect(canvas.queryByText(/You've finished this/)).toBeNull())
    await expect(hintDismissed).toBe(true)
  },
}

export const Archived: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id'), () => HttpResponse.json(archivedSeriesDto(1)))) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: /Lanterns Over Kasumi/ })).toBeVisible()
    await expect(await canvas.findByText(/Archived on .*\. Maki is not checking sources for this series\./)).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Restore to library' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Remove files' })).toBeVisible()
    const download = await canvas.findByRole('button', { name: /^Download .* wanted$/ })
    await waitFor(() => expect(download).toHaveAttribute('aria-disabled', 'true'))
    await userEvent.click(download)
    await expect(canvas.queryByRole('dialog')).toBeNull()
    const releases = await canvas.findByRole('button', { name: 'Search releases' })
    await waitFor(() => expect(releases).toHaveAttribute('aria-disabled', 'true'))
    await userEvent.click(releases)
    await expect(canvas.queryByRole('dialog')).toBeNull()
  },
}

export const ArchivedRestoreAsksAboutFiles: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json({ ...archivedSeriesDto(1), chapterFileCount: 0, removedChapterCount: 142 }),
      ),
      archivePreview({ redownloadableChapters: 142 }),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Restore to library' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText('Download the 142 removed chapters again?')).toBeVisible()
  },
}

/** The restore went through but the download could not be queued: the toast says why. */
export const ArchivedRestoreQueueError: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json({ ...archivedSeriesDto(1), chapterFileCount: 0, removedChapterCount: 142 }),
      ),
      archivePreview({ redownloadableChapters: 142 }),
      http.post(api('/series/:id/restore'), () => HttpResponse.json({ queued: 0, queueError: 'Downloads are paused' })),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Restore to library' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Restore and download' }))
    await expect(
      await within(canvasElement.ownerDocument.body).findByText(/the removed chapters were not queued: Downloads are paused/),
    ).toBeVisible()
  },
}

export const Hiatus: Story = {
  parameters: at(4),
}

export const Cancelled: Story = {
  parameters: at(12),
}

export const ManyUnreadChapters: Story = {
  parameters: at(3, '?tab=chapters'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Chapters' })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText(/Ch\. \d+/).length).toBeGreaterThan(5))
  },
}
