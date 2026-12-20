import { getFail } from '@sb/mocks/api'
import { chaptersFor, scenarios, seriesMsw } from '@sb/mocks/series'
import { bodyOf, clickBtn, clickRole, dialogOf, expect, goneRole, noRole, noText, roleAttr, route, seeAll, seeRole, seeText, wf, within, type Meta, type StoryObj } from '@sb/storyHelpers'
import SeriesDetailPage from './SeriesDetailPage'

const at = (id: number, query = '') => route('/series/:id', [`/series/${id}${query}`])
const meta = { title: 'Pages/SeriesDetailPage/Chapters', component: SeriesDetailPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...at(1, '?tab=chapters'), msw: seriesMsw() } } satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>
export const ChaptersTab: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeRole(canvas, 'heading', 'Chapters')
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search chapters' }), '52')
    await seeAll(canvas, /52/)
  },
}
export const ChaptersLoadFailed: Story = {
  parameters: { msw: seriesMsw(getFail('/chapter', 500, 'The database is busy')) },
  play: async ({ canvas }) => {
    await wf(() => {
      const title = canvas.getByText("Couldn't load the chapters")
      expect(title).toBeVisible()
      expect(within(title.closest<HTMLElement>('.callout')!).getByText('The database is busy')).toBeVisible()
    })
    await noText(canvas, 'No chapters known.')
  },
}
export const ShowInChaptersKeepsTheSavedFilter: Story = {
  parameters: at(1),
  beforeEach: () => {
    localStorage.setItem('series-chapter-filter', 'downloaded')
    localStorage.setItem('hero-progress-view', 'map')
    return () => { localStorage.removeItem('series-chapter-filter'); localStorage.removeItem('hero-progress-view') }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const map = within(await canvas.findByRole('group', { name: /^Chapters 1 to 142/ }))
    await clickBtn(map, userEvent, /^Chapter 140, wanted/)
    await clickBtn(await dialogOf(/^Chapter 140, wanted/, canvasElement), userEvent, 'Show in Chapters')
    await expect((await canvas.findAllByText(/Ch\. 140\b/, undefined, { timeout: 5000 }))[0]).toBeVisible()
    await expect(localStorage.getItem('series-chapter-filter')).toBe('downloaded')
  },
}
export const ChapterFilterMissing: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'radio', /^Not downloaded/)
    await expect((await canvas.findAllByText(/Ch\. 17\b/))[0]).toBeVisible()
  },
}
export const ChapterColumnsHidden: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRole(canvas, 'columnheader', /^Source/)
    await clickBtn(canvas, userEvent, 'Sort and columns')
    const picker = bodyOf(canvasElement)
    await clickRole(picker, userEvent, 'checkbox', 'Source')
    await clickRole(picker, userEvent, 'checkbox', 'Released')
    await userEvent.keyboard('{Escape}')
    await goneRole(canvas, 'columnheader', /^Source/)
    await noRole(canvas, 'columnheader', /^Released/)
    await expect(canvas.getByRole('columnheader', { name: /^Status/ })).toBeVisible()
  },
}
export const ChapterSortedByReleaseDate: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Sort and columns')
    await clickRole(bodyOf(canvasElement), userEvent, 'radio', 'Release date')
    await userEvent.keyboard('{Escape}')
    await clickBtn(canvas, userEvent, 'Sort newest release first')
    const newest = Math.max(...chaptersFor(1, scenarios[1].shape).map((c) => c.number ?? 0))
    await wf(() => expect(canvas.getAllByRole('row')[1]).toHaveTextContent(new RegExp(`Ch\\. ${newest}(?![\\d.])`)))
  },
}
export const ChaptersGroupedByVolume: Story = {
  play: async ({ canvas, userEvent }) => {
    const header = await seeRole(canvas, 'button', 'Collapse Volume 1')
    await expect(canvas.getByRole('button', { name: 'Collapse Volume 2' })).toBeVisible()
    await userEvent.click(header)
    await roleAttr(canvas, 'button', 'Expand Volume 1', 'aria-expanded', 'false')
    await noText(canvas, 'Chapter 2')
  },
}
export const ChaptersUngroupedByRelease: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRole(canvas, 'button', 'Collapse Volume 1')
    await clickBtn(canvas, userEvent, 'Sort and columns')
    const picker = bodyOf(canvasElement)
    await clickRole(picker, userEvent, 'radio', 'Release date')
    await goneRole(canvas, 'button', /^Collapse Volume /)
    await seeText(picker, /grouping is off while sorting by release date/)
  },
}
export const ChaptersGroupingOff: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRole(canvas, 'button', 'Collapse Volume 1')
    await clickBtn(canvas, userEvent, 'Sort and columns')
    await clickRole(bodyOf(canvasElement), userEvent, 'switch', 'Group by volume')
    await goneRole(canvas, 'button', /^Collapse Volume /)
  },
}
export const VolumeShiftRangeAcrossGroups: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Select')
    const rows = await canvas.findAllByRole('row', { selected: false })
    await userEvent.click(rows.find((r) => /Ch\. 8(?![\d.])/.test(r.textContent ?? ''))!)
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(rows.find((r) => /Ch\. 11(?![\d.])/.test(r.textContent ?? ''))!)
    await userEvent.keyboard('{/Shift}')
    await wf(() => expect(canvas.getByText(/^\d+ selected$/).textContent).toBe('5 selected'))
  },
}
