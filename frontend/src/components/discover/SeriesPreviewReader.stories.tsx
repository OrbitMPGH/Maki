import { http, HttpResponse } from 'msw'
import { api, cover, getFail, getJson } from '@sb/mocks/api'
import { discoverPage, previewFailed, previewFetching, previewReady } from '@sb/mocks/discover'
import { mswStory, bodyOf, called, clickBtn, clickText, fn, isChecked, seeRole, seeText, type Meta, type StoryObj } from '@sb/storyHelpers'
import { SeriesPreviewReader } from './SeriesPreviewReader'

const meta = {
  component: SeriesPreviewReader, tags: ['ai-generated'],
  args: { providerId: '30000', title: 'The Salt Cartographer', coverUrl: cover('The Salt Cartographer'), seriesType: 'manga', onClose: fn() },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof SeriesPreviewReader>
export default meta
type Story = StoryObj<typeof meta>
const previewMsw = (build: (id: string) => unknown) => http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(build(String(params.id)) as never))
export const Ready: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await seeRole(b, 'button', 'Close preview')
    await isChecked(b, 'radio', 'Paged')
    await clickBtn(b, userEvent, 'Close preview')
    await called(args.onClose)
  },
}
export const ScrollMode: Story = {
  play: async ({ canvasElement, userEvent }) => { const b = bodyOf(canvasElement); await clickText(b, userEvent, 'Scroll'); await isChecked(b, 'radio', 'Scroll') },
}
export const StillFetching: Story = {
  parameters: { msw: discoverPage(previewMsw(previewFetching)) },
  play: async ({ canvasElement }) => { const b = bodyOf(canvasElement); await seeRole(b, 'button', 'Close preview'); await seeText(b, 'Fetching, 3 of 8 pages') },
}
export const Expired = mswStory(discoverPage(getFail('/preview/:id', 404, 'That preview has expired')))
export const NoSource = mswStory(discoverPage(previewMsw(previewFailed)))
export const ClaimedByReadingProfile: Story = {
  args: { seriesType: 'manhwa' },
  parameters: { msw: discoverPage(getJson('/readingprofiles', [{ id: 1, name: 'Webtoon', seriesTypes: ['manhwa'], prefs: { mode: 'vertical' } }]), previewMsw(previewReady)) },
  play: async ({ canvasElement }) => { const b = bodyOf(canvasElement); await seeRole(b, 'radio', 'Scroll'); await isChecked(b, 'radio', 'Scroll') },
}
