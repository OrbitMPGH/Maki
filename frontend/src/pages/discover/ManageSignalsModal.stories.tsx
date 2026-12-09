import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { discoverPage, feedbackLab, resetTabState } from '../../../.storybook/mocks/discover'
import { ManageSignalsModal } from './ManageSignalsModal'

const meta = {
  component: ManageSignalsModal,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: { opened: true, onClose: fn() },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof ManageSignalsModal>

export default meta
type Story = StoryObj<typeof meta>

const body = (el: HTMLElement) => within(el.ownerDocument.body)

export const Titles: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    const all = await within(dialog).findByRole('button', { name: /^All\s*\d+$/ })
    await waitFor(() => expect(all).toHaveAttribute('aria-pressed', 'true'))
    await expect(await within(dialog).findByText('Lanterns Over Kasumi')).toBeVisible()
  },
}

export const FilteredToHidden: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('button', { name: /^Hidden\s*\d+$/ }))
    await expect(await within(dialog).findByText(/Showing \d+ of \d+/)).toBeVisible()
  },
}

export const RowActions: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Actions for Lanterns Over Kasumi' }))
    await expect(await body(canvasElement).findByRole('menu')).toBeVisible()
  },
}

export const SearchNoMatches: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await userEvent.type(await within(dialog).findByPlaceholderText('Search titles'), 'zzzz nothing')
    await expect(await within(dialog).findByText('No titles match "zzzz nothing"')).toBeVisible()
    await expect(within(dialog).queryByText(/Showing \d+ of \d+/)).toBeNull()
  },
}

export const AnimeTab: Story = {
  args: { initialTab: 'anime' },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await expect(await within(dialog).findByRole('tab', { name: 'Anime' })).toBeVisible()
  },
}

export const NoAnimeSignals: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/feedback-lab'), () =>
        HttpResponse.json({ ...feedbackLab, capabilities: { ...feedbackLab.capabilities, animeSignals: false } }),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await within(dialog).findByText('Lanterns Over Kasumi')
    await expect(within(dialog).queryByRole('tab', { name: 'Anime' })).toBeNull()
  },
}

export const Loading: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/feedback'), () => neverResolve())),
  },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await expect(await within(dialog).findByPlaceholderText('Search titles')).toBeVisible()
    await expect(within(dialog).queryByText(/No titles/)).toBeNull()
    await expect(within(dialog).queryByText(/Showing \d+ of \d+/)).toBeNull()
  },
}

export const Empty: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/feedback-lab'), () => HttpResponse.json({ ...feedbackLab, sources: [] })),
      http.get(api('/recommendations/feedback'), () =>
        HttpResponse.json({ items: [], nextCursor: null, feedbackRevision: 7, signalRevision: 3 }),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await expect(await within(dialog).findByText('No titles yet')).toBeVisible()
    await expect(within(dialog).queryByText(/Showing \d+ of \d+/)).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/feedback-lab'), () => failWith(500, 'Feedback store unavailable'))),
  },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await expect(await within(dialog).findByText("Couldn't load your signals")).toBeVisible()
    await expect(within(dialog).getByText('Feedback store unavailable')).toBeVisible()
    await expect(within(dialog).queryByText(/No titles/)).toBeNull()
  },
}

export const AnimeLoading: Story = {
  args: { initialTab: 'anime' },
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/anime-signals'), () => neverResolve())),
  },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog')
    await expect(await within(dialog).findByRole('tab', { name: 'Anime' })).toBeVisible()
    await expect(within(dialog).queryByPlaceholderText('Search shows')).toBeNull()
  },
}
