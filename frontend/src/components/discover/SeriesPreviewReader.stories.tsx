import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, cover, failWith } from '../../../.storybook/mocks/api'
import {
  discoverPage,
  previewFailed,
  previewFetching,
  previewReady,
} from '../../../.storybook/mocks/discover'
import { useAuth } from '../../auth/AuthProvider'
import { SeriesPreviewReader } from './SeriesPreviewReader'
import type { AddToLibrary } from './useAddToLibrary'

/** The add flow a window holds, reduced to what the last page uses. */
const flow = (fields: Partial<AddToLibrary> = {}) =>
  ({ canAdd: true, seriesId: null, addedSeriesId: null, adding: false, add: fn(async () => 'added'), ...fields }) as AddToLibrary

const meta = {
  component: SeriesPreviewReader,
  tags: ['ai-generated'],
  args: {
    providerId: '30000',
    title: 'The Salt Cartographer',
    coverUrl: cover('The Salt Cartographer'),
    seriesType: 'manga',
    onClose: fn(),
    add: flow(),
    shortlistSource: { savedFrom: 'rail:trending' },
    onLeave: fn(),
  },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
  render: function Shown(args) {
    const { can } = useAuth()
    return <SeriesPreviewReader {...args} add={{ ...args.add, canAdd: can('AddSeries') }} />
  },
} satisfies Meta<typeof SeriesPreviewReader>

export default meta
type Story = StoryObj<typeof meta>

const body = (el: HTMLElement) => within(el.ownerDocument.body)

export const Ready: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const close = await body(canvasElement).findByRole('button', { name: 'Close preview' })
    await waitFor(() => expect(body(canvasElement).getByRole('radio', { name: 'Paged' })).toBeChecked())
    await userEvent.click(close)
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const ScrollMode: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await userEvent.click(await body(canvasElement).findByText('Scroll'))
    await waitFor(() => expect(body(canvasElement).getByRole('radio', { name: 'Scroll' })).toBeChecked())
  },
}

export const StillFetching: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(previewFetching(String(params.id)))),
    ),
  },
  play: async ({ canvasElement }) => {
    await expect(await body(canvasElement).findByRole('button', { name: 'Close preview' })).toBeVisible()
    // The first pages show while the rest arrive, and the page badge says so.
    await expect(await body(canvasElement).findByText('Fetching, 3 of 8 pages')).toBeVisible()
  },
}

export const Expired: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/preview/:id'), () => failWith(404, 'That preview has expired'))),
  },
}

export const NoSource: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(previewFailed(String(params.id)))),
    ),
  },
}

export const ClaimedByReadingProfile: Story = {
  args: { seriesType: 'manhwa' },
  parameters: {
    msw: discoverPage(
      http.get(api('/readingprofiles'), () =>
        HttpResponse.json([
          {
            id: 1,
            name: 'Webtoon',
            seriesTypes: ['manhwa'],
            prefs: { mode: 'vertical' },
          },
        ]),
      ),
      http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(previewReady(String(params.id)))),
    ),
  },
  play: async ({ canvasElement }) => {
    const scroll = await body(canvasElement).findByRole('radio', { name: 'Scroll' })
    await waitFor(() => expect(scroll).toBeChecked())
  },
}

/** Turns to the page after the last one, and waits until its buttons take a press. */
async function toTheEnd(canvasElement: HTMLElement, keyboard: (keys: string) => Promise<void>) {
  await waitFor(() => expect(body(canvasElement).getByRole('radio', { name: 'Paged' })).toBeChecked())
  await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.reader-surface')).not.toBeNull())
  for (let page = 0; page < 6; page++) await keyboard('{PageDown}')
  const question = await body(canvasElement).findByRole('heading', { name: /Want the rest\?|In your library/ })
  await new Promise((done) => setTimeout(done, 450))
  return question
}

/** After the last page: add it, save it, or never see it again. */
export const EndOfThePreview: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    await toTheEnd(canvasElement, userEvent.keyboard)
    const page = body(canvasElement)
    await expect(page.getByRole('button', { name: 'Add to library' })).toHaveFocus()
    await expect(page.getByRole('button', { name: 'Not for me' })).toBeVisible()
    await userEvent.click(page.getByRole('button', { name: 'Shortlist' }))
    await waitFor(() => expect(args.onLeave).toHaveBeenCalled())
  },
}

export const EndForWhoeverMayOnlyAsk: Story = {
  parameters: { auth: 'reader' },
  play: async ({ args, canvasElement, userEvent }) => {
    await toTheEnd(canvasElement, userEvent.keyboard)
    await userEvent.click(body(canvasElement).getByRole('button', { name: 'Request' }))
    await expect(args.onClose).toHaveBeenCalled()
  },
}

/** Opened from the Shortlist tab: it is on the list already. */
export const EndFromTheShortlist: Story = {
  args: { shortlistSource: null },
  play: async ({ canvasElement, userEvent }) => {
    await toTheEnd(canvasElement, userEvent.keyboard)
    await expect(body(canvasElement).queryByRole('button', { name: 'Shortlist' })).toBeNull()
  },
}

export const EndOnceAdded: Story = {
  args: { add: flow({ seriesId: 3, addedSeriesId: 3 }) },
  play: async ({ canvasElement, userEvent }) => {
    await toTheEnd(canvasElement, userEvent.keyboard)
    await expect(body(canvasElement).getByRole('button', { name: 'Go to series' })).toHaveFocus()
    await expect(body(canvasElement).getByRole('button', { name: 'Not for me' })).toHaveAttribute('inert')
  },
}

export const EndOnAPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvasElement, userEvent }) => {
    await toTheEnd(canvasElement, userEvent.keyboard)
    await expect(body(canvasElement).getByRole('button', { name: 'Stay here' })).toBeVisible()
  },
}
