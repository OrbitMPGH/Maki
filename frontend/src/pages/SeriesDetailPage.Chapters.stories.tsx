import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { chaptersFor, scenarios, seriesMsw } from '../../.storybook/mocks/series'
import { volumeInPlaceItem } from '../../.storybook/mocks/operations/queue'
import SeriesDetailPage from './SeriesDetailPage'
import { expectPicked } from '../../.storybook/selectionBar'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })
const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

/** Read to the end, so the table opens at its start. */
const fromTheStart = http.get(api('/reader/series/:id/continue'), () => HttpResponse.json(null))

const meta = {
  title: 'Pages/SeriesDetailPage/Chapters',
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at(1), msw: seriesMsw(fromTheStart) },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

export const ChaptersTab: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'Chapters' })).toBeVisible()
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search chapters' }), '52')
    await waitFor(() => expect(canvas.getAllByText(/52/).length).toBeGreaterThan(0))
  },
}

export const ChaptersLoadFailed: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(http.get(api('/chapter'), () => failWith(500, 'The database is busy'))),
  },
  play: async ({ canvas }) => {
    // The hero's chapter map reads the same failed list and can say so too, depending on the
    // progress view an earlier story left behind, so the reason is looked for in this callout.
    await waitFor(() => {
      const title = canvas.getByText("Couldn't load the chapters")
      expect(title).toBeVisible()
      expect(within(title.closest<HTMLElement>('.callout')!).getByText('The database is busy')).toBeVisible()
    })
    await expect(canvas.queryByText('No chapters known.')).toBeNull()
  },
}

/** "Show in Chapters" on a chapter the saved filter hides clears the filter for this visit only. */
export const ShowInChaptersKeepsTheSavedFilter: Story = {
  beforeEach: () => {
    localStorage.setItem('series-chapter-filter', 'downloaded')
    localStorage.setItem('hero-progress-view', 'map')
    return () => {
      localStorage.removeItem('series-chapter-filter')
      localStorage.removeItem('hero-progress-view')
    }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const map = await canvas.findByRole('group', { name: /^Chapters 1 to 142/ })
    await userEvent.click(await within(map).findByRole('button', { name: /^Chapter 140, wanted/ }))
    const popover = await body(canvasElement).findByRole('dialog', { name: /^Chapter 140, wanted/ })
    await userEvent.click(within(popover).getByRole('button', { name: 'Show in Chapters' }))
    await expect((await canvas.findAllByText(/Ch\. 140\b/, undefined, { timeout: 5000 }))[0]).toBeVisible()
    await expect(localStorage.getItem('series-chapter-filter')).toBe('downloaded')
  },
}

export const ChapterFilterMissing: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Show' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitemradio', { name: /^Not downloaded/ }))
    await expect((await canvas.findAllByText(/Ch\. 17\b/))[0]).toBeVisible()
  },
}

/** Chapters a volume is bringing are on their way, and the count left to download leaves them out. */
export const ChaptersComingWithAVolume: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(
      http.get(api('/chapter'), () =>
        HttpResponse.json(chaptersFor(1, { limit: 36, missing: [19, 20, 21, 22, 23, 30], trailingMissing: 0 })),
      ),
      http.get(api('/queue'), () => HttpResponse.json({ items: [volumeInPlaceItem], total: 1, page: 1, pageSize: 200 })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('In place of 5 chapters')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('Downloading 37%').length).toBe(5))
    await expect(canvas.getByRole('button', { name: 'Download 1 wanted' })).toBeVisible()
  },
}

export const ChapterColumnsHidden: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('columnheader', { name: /^Source/ })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Sort and columns' }))
    const picker = body(canvasElement)
    await userEvent.click(await picker.findByRole('checkbox', { name: 'Source' }))
    await userEvent.click(picker.getByRole('checkbox', { name: 'Released' }))
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvas.queryByRole('columnheader', { name: /^Source/ })).toBeNull())
    await expect(canvas.queryByRole('columnheader', { name: /^Released/ })).toBeNull()
    await expect(canvas.getByRole('columnheader', { name: /^Status/ })).toBeVisible()
  },
}

export const ChapterSortedByReleaseDate: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Sort and columns' }))
    await userEvent.click(await body(canvasElement).findByRole('radio', { name: 'Release date' }))
    await userEvent.keyboard('{Escape}')
    await userEvent.click(await canvas.findByRole('button', { name: 'Sort newest release first' }))
    const newest = Math.max(...chaptersFor(1, scenarios[1].shape).map((c) => c.number ?? 0))
    await waitFor(() => expect(canvas.getAllByRole('row')[1]).toHaveTextContent(new RegExp(`Ch\\. ${newest}(?![\\d.])`)))
  },
}

export const ChaptersGroupedByVolume: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, userEvent }) => {
    const header = await canvas.findByRole('button', { name: 'Collapse Volume 1' })
    await expect(header).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Collapse Volume 2' })).toBeVisible()
    await userEvent.click(header)
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Expand Volume 1' })).toHaveAttribute('aria-expanded', 'false'))
    await expect(canvas.queryByText('Chapter 2')).toBeNull()
  },
}

export const ChaptersUngroupedByRelease: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Collapse Volume 1' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Sort and columns' }))
    const picker = body(canvasElement)
    await userEvent.click(await picker.findByRole('radio', { name: 'Release date' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Collapse Volume / })).toBeNull())
    await expect(await picker.findByText(/grouping is off while sorting by release date/)).toBeVisible()
  },
}

export const ChaptersGroupingOff: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Collapse Volume 1' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Sort and columns' }))
    await userEvent.click(await body(canvasElement).findByRole('switch', { name: 'Group by volume' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Collapse Volume / })).toBeNull())
  },
}

export const VolumeShiftRangeAcrossGroups: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Select' }))
    const rows = await canvas.findAllByRole('row', { selected: false })
    const first = rows.find((r) => /Ch\. 8(?![\d.])/.test(r.textContent ?? ''))!
    const last = rows.find((r) => /Ch\. 11(?![\d.])/.test(r.textContent ?? ''))!
    await userEvent.click(first)
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(last)
    await userEvent.keyboard('{/Shift}')
    // 8, 9, 10, the 10.5 special and 11: the range runs through the Vol. 2 header.
    await expectPicked(canvasElement, '5 selected')
  },
}

/** A series being read opens the table on the page with its next chapter, marked in its row. */
export const OpensAtTheNextChapter: Story = {
  parameters: { ...at(1, '?tab=chapters'), msw: seriesMsw() },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const row = (await canvas.findByText('Next')).closest('tr')!
    await expect(row).toHaveTextContent(/Ch\. 132(?![\d.])/)
    await expect(canvas.queryByRole('button', { name: 'Collapse Volume 1' })).toBeNull()
    // From another page a button leads back to it.
    const pages = canvasElement.querySelectorAll<HTMLElement>('.mantine-Pagination-control')
    await userEvent.click([...pages].find((p) => /^Chapters 1\D/.test(p.getAttribute('aria-label') ?? ''))!)
    await canvas.findByRole('button', { name: 'Collapse Volume 1' })
    // The button is always there, and inert until the table has been measured.
    const back = await canvas.findByRole('button', { name: 'Go to ch. 132' })
    await waitFor(() => expect(back.closest('[inert]')).toBeNull())
    await userEvent.click(back)
    await expect(await canvas.findByText('Next')).toBeVisible()
  },
}

/** A remembered filter with nothing in this series stays in use, and the empty table offers the way out. */
export const RememberedFilterWithNothing: Story = {
  parameters: at(2, '?tab=chapters'),
  beforeEach: () => {
    localStorage.setItem('series-chapter-filter', 'fileMissing')
    return () => localStorage.removeItem('series-chapter-filter')
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('No chapters match this search and filter.')).toBeVisible()
    await expect(canvas.getByRole('button', { name: /File missing$/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Clear filters' }))
    await expect(await canvas.findByRole('button', { name: 'Show' })).toBeVisible()
    await expect((await canvas.findAllByText(/Ch\. 1(?![\d.])/))[0]).toBeVisible()
  },
}
