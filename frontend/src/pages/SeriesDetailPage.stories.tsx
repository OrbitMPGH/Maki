import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, getJson, postJson } from '../../.storybook/mocks/api'
import { archivePreview, archivedSeriesDto, hintedSeriesDto, seriesMsw } from '../../.storybook/mocks/series'
import { bodyOf, clickBtn, dialogOf, noRole, noText, openDialog, route, seeRole, seeRoles, seeText } from '../../.storybook/storyHelpers'
import SeriesDetailPage from './SeriesDetailPage'

const at = (id: number, query = '') => route('/series/:id', [`/series/${id}${query}`])
const msw = (...h: Parameters<typeof seriesMsw>) => ({ msw: seriesMsw(...h) })
const removedArchived = [
  getJson('/series/:id', { ...archivedSeriesDto(1), chapterFileCount: 0, removedChapterCount: 142 }),
  archivePreview({ redownloadableChapters: 142 }),
]

const meta = {
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw() },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const Ongoing: Story = {
  play: async ({ canvas }) => {
    await seeRoles(canvas, 'heading', /Lanterns Over Kasumi/, 'Sources')
    await seeText(canvas, 'Synopsis')
    await waitFor(() => expect(canvas.getByRole('tab', { name: /details/i })).toHaveAttribute('aria-selected', 'true'))
  },
}

export const YourReading: Story = {
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Your reading'); await expect(canvas.getByText('11h 44m')).toBeVisible() },
}

export const NoReadingTimeRecorded: Story = {
  parameters: at(2),
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Metadata'); await noRole(canvas, 'heading', 'Your reading') },
}

export const Completed: Story = {
  parameters: at(2),
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', /The Ninth Kitchen/); await noText(canvas, /You've finished this/) },
}

export const FinishedArchiveHint: Story = {
  parameters: { ...at(2), ...msw(getJson('/series/:id', hintedSeriesDto(2))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, "You've finished this. Archive it?")
    await expect((await openDialog(canvas, userEvent, 'Archive', undefined, canvasElement)).getByRole('button', { name: 'Archive' })).toBeVisible()
  },
}

const ratingHintStory = (extra: (r: number | null) => object, playFn: (getRated: () => number | null) => Story['play']): Story => {
  let value: number | null = null
  return {
    beforeEach: () => { value = null },
    parameters: {
      ...at(2),
      ...msw(
        getJson('/series/:id', () => ({ ...hintedSeriesDto(2), rating: value, rateHintEligible: value == null, ...extra(value) })),
        http.put(api('/series/:id/rating'), async ({ request }) => {
          value = ((await request.json()) as { rating: number | null }).rating
          return HttpResponse.json({ rating: value })
        }),
      ),
    },
    play: playFn(() => value),
  }
}

export const FinishedRateHint: Story = ratingHintStory(() => ({}), (getRated) => async ({ canvas, canvasElement, userEvent }) => {
  await seeText(canvas, "You've finished this. How was it?")
  await noText(canvas, "You've finished this. Archive it?")
  await clickBtn(within(canvas.getByRole('group', { name: 'Rate this series' })), userEvent, 'Very good 8')
  await waitFor(() => expect(getRated()).toBe(8))
  await seeText(canvas, "You've finished this. Archive it?")
  await clickBtn(bodyOf(canvasElement), userEvent, 'Undo')
  await waitFor(() => expect(getRated()).toBeNull())
})

export const FinishedSoFarRatedWithoutUndo: Story = ratingHintStory(
  (v) => ({ provisionalRating: v == null ? 6.5 : null }),
  (getRated) => async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(within(await canvas.findByRole('group', { name: 'Rate this series' })), userEvent, 'Very good 8')
    await waitFor(() => expect(getRated()).toBe(8))
    const body = bodyOf(canvasElement)
    await seeText(body, 'Rated 8/10')
    await noRole(body, 'button', 'Undo')
  },
)

let hintDismissed = false
export const FinishedArchiveHintDismissed: Story = {
  beforeEach: () => { hintDismissed = false },
  parameters: {
    ...at(2),
    ...msw(
      getJson('/series/:id', () => ({ ...hintedSeriesDto(2), archiveHintEligible: !hintDismissed })),
      http.post(api('/series/:id/archive-hint/dismiss'), () => { hintDismissed = true; return new HttpResponse(null, { status: 204 }) }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Dismiss')
    await waitFor(() => expect(canvas.queryByText(/You've finished this/)).toBeNull())
    await expect(hintDismissed).toBe(true)
  },
}

export const Archived: Story = {
  parameters: msw(getJson('/series/:id', archivedSeriesDto(1))),
  play: async ({ canvas, userEvent }) => {
    await seeRole(canvas, 'heading', /Lanterns Over Kasumi/)
    await seeText(canvas, /Archived on .*\. Maki is not checking sources for this series\./)
    await seeRoles(canvas, 'button', 'Restore to library', 'Remove files')
    for (const name of [/^Download .* wanted$/, 'Search releases']) {
      const btn = await canvas.findByRole('button', { name })
      await waitFor(() => expect(btn).toHaveAttribute('aria-disabled', 'true'))
      await userEvent.click(btn)
      await noRole(canvas, 'dialog')
    }
  },
}

export const ArchivedRestoreAsksAboutFiles: Story = {
  parameters: msw(...removedArchived),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(await openDialog(canvas, userEvent, 'Restore to library', undefined, canvasElement), 'Download the 142 removed chapters again?')
  },
}

export const ArchivedRestoreQueueError: Story = {
  parameters: msw(...removedArchived, postJson('/series/:id/restore', { queued: 0, queueError: 'Downloads are paused' })),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Restore to library')
    await clickBtn(await dialogOf(undefined, canvasElement), userEvent, 'Restore and download')
    await seeText(bodyOf(canvasElement), /the removed chapters were not queued: Downloads are paused/)
  },
}

export const Hiatus: Story = { parameters: at(4) }
export const Cancelled: Story = { parameters: at(12) }

export const ManyUnreadChapters: Story = {
  parameters: at(3, '?tab=chapters'),
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'Chapters')
    await waitFor(() => expect(canvas.getAllByText(/Ch\. \d+/).length).toBeGreaterThan(5))
  },
}
