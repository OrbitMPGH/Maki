import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../../.storybook/mocks/api'
import { chaptersFor, progressFor, scenarios, seriesMsw } from '../../../.storybook/mocks/series'
import { uiSettings } from '../../../.storybook/mocks/shared'
import { onPhone } from '../../../.storybook/phone'
import { volumeInPlaceItem } from '../../../.storybook/mocks/operations/queue'
import type { ChapterView } from '../../api/hooks'
import SeriesDetailPage from './SeriesDetailPage'
import { expectPicked, selectionBar } from '../../../.storybook/selectionBar'

const at = (id: number, query = '') => ({ router: { path: '/series/:id', initialEntries: [`/series/${id}${query}`] } })
const phone = onPhone('smallPhone')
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

const settingsWith = (chapterView: ChapterView) =>
  http.get(api('/settings/ui'), () => HttpResponse.json({ ...uiSettings, chapterView }))

export const ChaptersTab: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'Chapters' })).toBeVisible()
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search chapters' }), '52')
    await waitFor(() => expect(canvas.getAllByText(/52/).length).toBeGreaterThan(0))
  },
}

/** The volumes as covers, for whoever chose that. A press on one opens the list at it, and the shelf is one press back. */
export const VolumesOnAShelf: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(fromTheStart, settingsWith({ foldFinished: true, hideUnwanted: false, showAs: 'shelf' })),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('link', { name: /^Read Volume 1, / })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Show Volume 3 in the list' }))
    await expect((await canvas.findAllByText(/Ch\. 19\b/, undefined, { timeout: 5000 }))[0]).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Back to the shelf' }))
    await expect(await canvas.findByRole('button', { name: 'Show Volume 3 in the list' })).toBeVisible()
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
    await userEvent.click(await canvas.findByRole('button', { name: 'View' }))
    const picker = body(canvasElement)
    await userEvent.click(await picker.findByRole('button', { name: /^Columns/ }))
    await userEvent.click(await picker.findByRole('checkbox', { name: 'Source' }))
    await userEvent.click(picker.getByRole('checkbox', { name: 'Released' }))
    await userEvent.keyboard('{Escape}{Escape}')
    await waitFor(() => expect(canvas.queryByRole('columnheader', { name: /^Source/ })).toBeNull())
    await expect(canvas.queryByRole('columnheader', { name: /^Released/ })).toBeNull()
    await expect(canvas.getByRole('columnheader', { name: /^Status/ })).toBeVisible()
  },
}

export const ChapterSortedByReleaseDate: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'View' }))
    await userEvent.click(await body(canvasElement).findByRole('button', { name: /^Order/ }))
    await userEvent.click(await body(canvasElement).findByRole('radio', { name: 'Release date' }))
    // The numbers are mixed now, so the bar of them is gone.
    await waitFor(() => expect(canvas.queryByRole('slider', { name: 'Chapters' })).toBeNull())
    await userEvent.keyboard('{Escape}{Escape}')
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
    await expect(await canvas.findByRole('button', { name: 'Collapse Volume 2' })).toBeVisible()
    await userEvent.click(header)
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Expand Volume 1' })).toHaveAttribute('aria-expanded', 'false'))
    await expect(canvas.queryByText('Chapter 2')).toBeNull()
  },
}

export const ChaptersUngroupedByRelease: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Collapse Volume 1' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'View' }))
    const picker = body(canvasElement)
    await userEvent.click(await picker.findByRole('button', { name: /^Order/ }))
    await userEvent.click(await picker.findByRole('radio', { name: 'Release date' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Collapse Volume / })).toBeNull())
    await userEvent.keyboard('{Escape}')
    await expect(await picker.findByRole('button', { name: /^Group by volume/ })).toBeDisabled()
    await expect(await picker.findByText(/grouping is off while sorting by release date/)).toBeVisible()
  },
}

export const ChaptersGroupingOff: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Collapse Volume 1' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'View' }))
    await userEvent.click(await body(canvasElement).findByRole('button', { name: /^Group by volume/ }))
    await userEvent.click(await body(canvasElement).findByRole('radio', { name: 'Off' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Collapse Volume / })).toBeNull())
  },
}

export const VolumeShiftRangeAcrossGroups: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Select' }))
    // The rows below the screen mount a moment after the ones on it.
    const last = (await canvas.findByText(/Ch\. 11(?![\d.])/)).closest('tr')!
    const first = canvas.getByText(/Ch\. 8(?![\d.])/).closest('tr')!
    await userEvent.click(first)
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(last)
    await userEvent.keyboard('{/Shift}')
    // 8, 9, 10, the 10.5 special and 11: the range runs through the Vol. 2 header.
    await expectPicked(canvasElement, '5 selected')
  },
}

/** A series being read opens the list at its next chapter, marked in its row. */
export const OpensAtTheNextChapter: Story = {
  parameters: { ...at(1, '?tab=chapters'), msw: seriesMsw() },
  play: async ({ canvas, canvasElement, userEvent }) => {
    // A placeholder stands in for the page until the place is known. When it goes, the page is there, with its bar.
    await waitFor(() => {
      expect(canvasElement.querySelector('[data-opening]')).toBeNull()
      expect(window.scrollY).toBeGreaterThan(0)
    })
    const bar = canvasElement.querySelector('.page-bar-box')!
    await expect(bar).toHaveAttribute('data-shown')
    await expect(bar).toHaveAttribute('data-still')
    const row = (await canvas.findByText('Next')).closest('tr')!
    await expect(row).toHaveTextContent(/Ch\. 132(?![\d.])/)
    await expect(canvas.queryByRole('button', { name: 'Collapse Volume 1' })).toBeNull()
    // From the start of the list a button leads back to it.
    canvas.getByRole('slider', { name: 'Chapters' }).focus()
    await userEvent.keyboard('{Home}')
    await canvas.findByRole('button', { name: 'Collapse Volume 1' })
    // The button is always there, and inert until the table has been measured.
    const back = await canvas.findByRole('button', { name: 'Go to ch. 132' })
    await waitFor(() => expect(back.closest('[inert]')).toBeNull())
    await userEvent.click(back)
    await expect(await canvas.findByText('Next')).toBeVisible()
  },
}

/** On a small phone the toolbar and the volume's heading are pinned over half of the screen. The next chapter opens under them. */
export const OpensAtTheNextChapterOnASmallPhone: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    ...phone.parameters,
    msw: seriesMsw(
      http.get(api('/reader/series/:id/continue'), () =>
        HttpResponse.json({ chapterId: chaptersFor(1, scenarios[1].shape).find((chapter) => chapter.volume === 5)!.id, page: 0 }),
      ),
    ),
  },
  globals: phone.globals,
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => {
      const { top } = canvas.getByText('Next').closest('tr')!.getBoundingClientRect()
      const over = [...canvasElement.querySelectorAll('tr.chapter-volume-row')].filter((heading) => heading.getBoundingClientRect().top <= top)
      expect(top).toBeGreaterThanOrEqual(Math.floor(over.at(-1)!.getBoundingClientRect().bottom))
      expect(top).toBeLessThan(window.innerHeight - 100)
    })
  },
}

/** "# wanted" on a phone's hero leads to the first wanted chapter, also out of a search. */
export const WantedFromTheHeroDuringASearch: Story = {
  parameters: { ...at(1, '?tab=chapters'), ...phone.parameters },
  globals: phone.globals,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search by chapter number or title' }), '5')
    await waitFor(() => expect(canvasElement.querySelectorAll('.chapter-table tbody tr[data-row-idx]').length).toBeLessThan(40))
    window.scrollTo(0, 0)
    await userEvent.click(canvasElement.querySelector('.series-attention button')!)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Search by chapter number or title' })).toHaveValue(''))
    // Where it stands once nothing moves any more: the page has left the hero, and the row is under what is pinned.
    let last = -1
    await waitFor(
      () => {
        const y = window.scrollY
        const still = y === last
        last = y
        expect(still).toBe(true)
      },
      { interval: 300 },
    )
    const { top } = canvas.getAllByText(/Ch\. 17\b/)[0].closest('tr')!.getBoundingClientRect()
    await expect(top).toBeGreaterThan(0)
    await expect(top).toBeLessThan(window.innerHeight - 40)
  },
}

/** The bar over a long list: keys and presses go there, and it says what a stretch holds. */
export const RangeBar: Story = {
  parameters: at(1, '?tab=chapters'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const bar = await canvas.findByRole('slider', { name: 'Chapters' })
    await expect(bar).toHaveAttribute('aria-valuemin', '1')
    await expect(bar.getAttribute('aria-valuetext')).toMatch(/on disk/)
    bar.focus()
    await userEvent.keyboard('{End}')
    await waitFor(() => expect(canvas.getAllByText(/Ch\. 142(?![\d.])/)[0]).toBeVisible())
    await expect(bar).toHaveAttribute('aria-valuenow', bar.getAttribute('aria-valuemax')!)
    // Pressing the middle brings the middle of the series under the toolbar.
    const box = bar.getBoundingClientRect()
    await userEvent.pointer({ keys: '[MouseLeft]', target: bar, coords: { clientX: box.left + box.width / 2, clientY: box.top + 5 } })
    await waitFor(() => {
      const head = canvasElement.querySelector('.series-detail-chapter-head')!.getBoundingClientRect().bottom
      const seen = canvas.getAllByText(/^(Vol\. \d+ )?Ch\. 7[0-9]$/).some((el) => {
        const { top } = el.getBoundingClientRect()
        return top >= head && top < head + 250
      })
      expect(seen).toBe(true)
    })
  },
}

/** Volumes read to the end are one line each, open on a press, and "All" says how many chapters are in them. */
export const FinishedVolumesFolded: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(
      fromTheStart,
      settingsWith({ foldFinished: true, hideUnwanted: false, showAs: 'list' }),
      http.get(api('/reader/series/:id/progress'), () => HttpResponse.json(progressFor(1, chaptersFor(1, scenarios[1].shape), 9))),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const heading = await canvas.findByRole('button', { name: 'Expand Volume 1' })
    await expect(canvas.getByRole('button', { name: 'Collapse Volume 2' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Select' }))
    const bar = await selectionBar(canvasElement)
    await expect(within(bar).getByRole('button', { name: /^All \d+, 9 of them in / })).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await userEvent.click(heading)
    await expect(await canvas.findByRole('button', { name: 'Collapse Volume 1' })).toBeVisible()
  },
}

/** Chapters with Wanted off and no file are left out, and the count over the list brings them back. */
export const UnwantedHidden: Story = {
  parameters: {
    ...at(1, '?tab=chapters'),
    msw: seriesMsw(
      fromTheStart,
      settingsWith({ foldFinished: false, hideUnwanted: true, showAs: 'list' }),
      http.get(api('/chapter'), () => HttpResponse.json(chaptersFor(1, { unwanted: [3, 4] }))),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const count = await canvas.findByRole('button', { name: '2 hidden' })
    await expect(canvas.queryByText(/Ch\. 3$/)).toBeNull()
    await userEvent.click(count)
    await expect((await canvas.findAllByText(/Ch\. 3$/))[0]).toBeVisible()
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
