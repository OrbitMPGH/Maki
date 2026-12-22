import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith } from '../../../.storybook/mocks/api'
import { chaptersFor } from '../../../.storybook/mocks/series/fixtures'
import { ComparePicker } from './ComparePicker'

const series = [
  { id: 1, title: 'Starlit Ferry', displayTitle: 'Starlit Ferry', sortTitle: 'Starlit Ferry' },
  { id: 2, title: 'The Ninth Kitchen', displayTitle: 'The Ninth Kitchen', sortTitle: 'Ninth Kitchen' },
]

const meta = {
  component: ComparePicker,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn(), onPick: fn() },
  parameters: {
    msw: settingsMsw(
      http.get(api('/series'), () => HttpResponse.json(series)),
      http.get(api('/chapter'), () => HttpResponse.json([])),
    ),
  },
} satisfies Meta<typeof ComparePicker>

export default meta
type Story = StoryObj<typeof meta>

const modalOf = async (canvasElement: HTMLElement) =>
  within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Pick another page' }))

export const PickASeries: Story = {
  play: async ({ canvasElement }) => {
    const modal = await modalOf(canvasElement)
    await expect(await modal.findByRole('button', { name: 'Starlit Ferry' })).toBeVisible()
  },
}

/** A search that matches nothing offers to clear it. */
export const SearchMatchesNothing: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const modal = await modalOf(canvasElement)
    await userEvent.type(await modal.findByRole('textbox', { name: 'Search your series' }), 'zzzz')
    const empty = await modal.findByText('No series match that search')
    await expect(empty).toBeVisible()
    await userEvent.click(within(empty.closest('.empty-state') as HTMLElement).getByRole('button', { name: 'Clear search' }))
    await expect(await modal.findByRole('button', { name: 'Starlit Ferry' })).toBeVisible()
  },
}

/** A series with no chapter files says so in place of the list. */
export const NoChapterFiles: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const modal = await modalOf(canvasElement)
    await userEvent.click(await modal.findByRole('button', { name: 'Starlit Ferry' }))
    await expect(await modal.findByText('This series has no chapter files to compare')).toBeVisible()
  },
}

export const SeriesFailToLoad: Story = {
  parameters: { msw: settingsMsw(http.get(api('/series'), () => failWith(500))) },
  play: async ({ canvasElement }) => {
    const modal = await modalOf(canvasElement)
    await expect(await modal.findByText("Couldn't load your series")).toBeVisible()
  },
}

/** Clearing the page number leaves the field empty, with the suggested page as its placeholder. */
export const ClearedPageStaysEmpty: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/series'), () => HttpResponse.json(series)),
      http.get(api('/chapter'), () => HttpResponse.json(chaptersFor(1, { limit: 3, trailingMissing: 0 }))),
    ),
  },
  play: async ({ canvasElement, userEvent }) => {
    const modal = await modalOf(canvasElement)
    await userEvent.click(await modal.findByRole('button', { name: 'Starlit Ferry' }))
    await userEvent.click(await modal.findByRole('button', { name: /Ch\. ?1\b/ }))
    const page = await modal.findByRole('textbox', { name: 'Page' })
    await expect(page).toHaveValue('')
    await expect(page).toHaveAttribute('placeholder', '12')

    await userEvent.type(page, '5')
    await expect(page).toHaveValue('5')
    await userEvent.clear(page)
    await expect(page).toHaveValue('')
    await expect(modal.getByRole('button', { name: 'Compare this page' })).toBeEnabled()
  },
}
