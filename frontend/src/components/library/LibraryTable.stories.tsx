import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { librarySeries, libraryTags } from '../../../.storybook/mocks/library'
import { withWidth } from '../../../.storybook/storyHelpers'
import type { SeriesDto } from '../../api/types'
import type { LibraryColumn } from './libraryColumns'
import { LibraryTableBody, LibraryTableFrame, LibraryTableHeader, LibraryTableRow } from './LibraryTable'

const columns: LibraryColumn[] = ['status', 'sources', 'tags', 'chapters', 'added']
const tagsById = new Map(libraryTags.map((t) => [t.id, t]))
const allTags = libraryTags.map((t) => t.id)
const noop = () => {}
const q = (el: ParentNode, sel: string) => el.querySelector<HTMLElement>(sel)!
const rows: SeriesDto[] = [
  { ...librarySeries[0], sources: ['mangadex', 'comick', 'weebcentral', 'mangapill'], enabledSources: ['mangadex', 'weebcentral'], tagIds: allTags },
  { ...librarySeries[1], sources: ['mangadex'], enabledSources: [], tagIds: allTags.slice(0, 1) },
  { ...librarySeries[2], sources: ['mangadex'], enabledSources: ['mangadex'] },
]
const Table = ({ selectedId, selectMode = false }: { selectedId?: number; selectMode?: boolean }) => (
  <LibraryTableFrame columns={columns} selectMode={selectMode}>
    <LibraryTableHeader columns={columns} selectMode={selectMode} sort="title" sortDir="asc" sorts={[]} onSort={noop} />
    <LibraryTableBody>
      {rows.map((series) => (
        <LibraryTableRow key={series.id} series={series} columns={columns} selectMode={selectMode} selected={series.id === selectedId}
          readTracking onToggle={noop} tagsById={tagsById} profileNames={new Map()} sourceLabel={(k) => k} />
      ))}
    </LibraryTableBody>
  </LibraryTableFrame>
)
const meta = { component: Table, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof Table>
export default meta
type Story = StoryObj<typeof meta>

export const ChipOverflow: Story = {
  play: async ({ canvasElement }) => {
    const [sources, tags] = canvasElement.querySelectorAll<HTMLElement>('.library-table-row[data-series-id] .library-table-chips')
    await waitFor(() => expect(tags.scrollWidth).toBeGreaterThan(tags.clientWidth))
    const last = tags.lastElementChild as HTMLElement
    await expect(last.getBoundingClientRect().right).toBeGreaterThan(tags.getBoundingClientRect().right)
    tags.scrollLeft = tags.scrollWidth
    await waitFor(() => expect(last.getBoundingClientRect().right).toBeLessThanOrEqual(tags.getBoundingClientRect().right + 1))
    await expect(sources.dataset.tip).toBe('mangadex, comick (disabled), weebcentral, mangapill (disabled)')
    await expect(tags.dataset.tip).toBe(libraryTags.map((t) => t.label).join(', '))
    const [, lone, plain] = canvasElement.querySelectorAll<HTMLElement>('.library-table-row[data-series-id]')
    await expect(q(lone, '.library-table-chips').dataset.tip).toBe('mangadex (disabled)')
    await expect(q(plain, '[data-col="sources"] .library-table-chips').dataset.tip).toBe('mangadex')
  },
}
export const DisabledSourceLabel: Story = { play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByText('Disabled', { exact: false })).toHaveLength(3)) } }
export const SelectedRow: Story = {
  args: { selectMode: true, selectedId: librarySeries[0].id },
  play: async ({ canvasElement }) => { await expect(getComputedStyle(q(canvasElement, '.library-table-row[data-selected]')).boxShadow).toBe('none') },
}
export const StickyTitle: Story = {
  decorators: [withWidth(640)],
  play: async ({ canvasElement }) => {
    const frame = q(canvasElement, '.library-table')
    const row = q(canvasElement, '.library-table-row[data-series-id]')
    const [title, added] = [q(row, '.library-table-title-cell'), q(row, '[data-col="added"]')]
    await waitFor(() => expect(frame.scrollWidth).toBeGreaterThan(frame.clientWidth))
    const [titleLeft, addedLeft] = [title.getBoundingClientRect().left, added.getBoundingClientRect().left]
    frame.scrollLeft = 200
    await waitFor(() => expect(added.getBoundingClientRect().left).toBeLessThan(addedLeft - 100))
    await expect(title.getBoundingClientRect().left).toBeCloseTo(titleLeft, 0)
  },
}
