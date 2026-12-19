import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, cover, getFail, getJson } from '../../../.storybook/mocks/api'
import { discoverPage, previewFailed, previewFetching, previewReady } from '../../../.storybook/mocks/discover'
import { bodyOf, clickBtn, clickText, isChecked, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { SeriesPreviewReader } from './SeriesPreviewReader'

const meta = {
  component: SeriesPreviewReader, tags: ['ai-generated'],
  args: { providerId: '30000', title: 'The Salt Cartographer', coverUrl: cover('The Salt Cartographer'), seriesType: 'manga', onClose: fn() },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof SeriesPreviewReader>
export default meta
type Story = StoryObj<typeof meta>

const previewMsw = (build: (id: string) => unknown) =>
  http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(build(String(params.id))))

export const Ready: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await seeRole(b, 'button', 'Close preview')
    await isChecked(b, 'radio', 'Paged')
    await clickBtn(b, userEvent, 'Close preview')
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}
export const ScrollMode: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickText(b, userEvent, 'Scroll')
    await isChecked(b, 'radio', 'Scroll')
  },
}
export const StillFetching: Story = {
  parameters: { msw: discoverPage(previewMsw(previewFetching)) },
  play: async ({ canvasElement }) => {
    const b = bodyOf(canvasElement)
    await seeRole(b, 'button', 'Close preview')
    await seeText(b, 'Fetching, 3 of 8 pages')
  },
}
export const Expired: Story = { parameters: { msw: discoverPage(getFail('/preview/:id', 404, 'That preview has expired')) } }
export const NoSource: Story = { parameters: { msw: discoverPage(previewMsw(previewFailed)) } }
export const ClaimedByReadingProfile: Story = {
  args: { seriesType: 'manhwa' },
  parameters: {
    msw: discoverPage(
      getJson('/readingprofiles', [{ id: 1, name: 'Webtoon', seriesTypes: ['manhwa'], prefs: { mode: 'vertical' } }]),
      previewMsw(previewReady),
    ),
  },
  play: async ({ canvasElement }) => { const b = bodyOf(canvasElement); await seeRole(b, 'radio', 'Scroll'); await isChecked(b, 'radio', 'Scroll') },
}
