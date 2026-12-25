import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { librarySeries, libraryTags } from '../../../.storybook/mocks/library'
import type { SeriesDto } from '../../api/types'
import type { LibraryColumn } from './libraryColumns'
import { LibraryTableBody, LibraryTableFrame, LibraryTableHeader, LibraryTableRow } from './LibraryTable'

const columns: LibraryColumn[] = ['status', 'sources', 'tags', 'chapters', 'added']
const tagsById = new Map(libraryTags.map((tag) => [tag.id, tag]))
const allTags = libraryTags.map((tag) => tag.id)

const rows: SeriesDto[] = [
  {
    ...librarySeries[0],
    sources: ['mangadex', 'comick', 'weebcentral', 'mangapill'],
    enabledSources: ['mangadex', 'weebcentral'],
    tagIds: allTags,
  },
  { ...librarySeries[1], sources: ['mangadex'], enabledSources: [], tagIds: allTags.slice(0, 1) },
  { ...librarySeries[2], sources: ['mangadex'], enabledSources: ['mangadex'] },
]

function Table({ selectedId, selectMode = false }: { selectedId?: number; selectMode?: boolean }) {
  return (
    <LibraryTableFrame columns={columns} selectMode={selectMode}>
      <LibraryTableHeader
        columns={columns}
        selectMode={selectMode}
        sort="title"
        sortDir="asc"
        sorts={[]}
        onSort={() => {}}
      />
      <LibraryTableBody>
        {rows.map((series) => (
          <LibraryTableRow
            key={series.id}
            series={series}
            columns={columns}
            selectMode={selectMode}
            selected={series.id === selectedId}
            readTracking
            onToggle={() => {}}
            tagsById={tagsById}
            profileNames={new Map()}
            sourceLabel={(key) => key}
          />
        ))}
      </LibraryTableBody>
    </LibraryTableFrame>
  )
}

const meta = {
  component: Table,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
} satisfies Meta<typeof Table>

export default meta
type Story = StoryObj<typeof meta>

/** More chips than the column holds: the cut chip stays, the cell scrolls sideways to the rest, and its tip lists every one. */
export const ChipOverflow: Story = {
  play: async ({ canvasElement }) => {
    const [sources, tags] = canvasElement.querySelectorAll<HTMLElement>('.library-table-row[data-series-id] .library-table-chips')
    await waitFor(() => expect(tags.scrollWidth).toBeGreaterThan(tags.clientWidth))
    const last = tags.lastElementChild as HTMLElement
    await expect(last.getBoundingClientRect().right).toBeGreaterThan(tags.getBoundingClientRect().right)
    tags.scrollLeft = tags.scrollWidth
    await waitFor(() => expect(last.getBoundingClientRect().right).toBeLessThanOrEqual(tags.getBoundingClientRect().right + 1))
    await expect(sources.dataset.tip).toBe('mangadex, comick (disabled), weebcentral, mangapill (disabled)')
    await expect(tags.dataset.tip).toBe(libraryTags.map((tag) => tag.label).join(', '))
    // A lone chip has a tip too, since a long label can be cut; a disabled one still says so.
    const [, lone, plain] = canvasElement.querySelectorAll<HTMLElement>('.library-table-row[data-series-id]')
    await expect(lone.querySelector<HTMLElement>('.library-table-chips')!.dataset.tip).toBe('mangadex (disabled)')
    await expect(plain.querySelector<HTMLElement>('[data-col="sources"] .library-table-chips')!.dataset.tip).toBe('mangadex')
  },
}

/** A disabled source says so in words, for screen readers and on hover: beside the grey dot, and by name behind the "+3". */
export const DisabledSourceLabel: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('comick (disabled), weebcentral, mangapill (disabled)')).toBeInTheDocument()
    await expect(canvas.getAllByText('Disabled')).toHaveLength(1)
  },
}

/** A selected row keeps its tint and check; no coloured edge. */
export const SelectedRow: Story = {
  args: { selectMode: true, selectedId: librarySeries[0].id },
  play: async ({ canvasElement }) => {
    const row = canvasElement.querySelector<HTMLElement>('.library-table-row[data-selected]')!
    await expect(getComputedStyle(row).boxShadow).toBe('none')
  },
}

/** The title stays in view while the other columns scroll sideways. */
export const StickyTitle: Story = {
  decorators: [
    (Story) => (
      <div style={{ width: 640 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvasElement }) => {
    const frame = canvasElement.querySelector<HTMLElement>('.library-table')!
    const row = canvasElement.querySelector<HTMLElement>('.library-table-row[data-series-id]')!
    const title = row.querySelector<HTMLElement>('.library-table-title-cell')!
    const added = row.querySelector<HTMLElement>('[data-col="added"]')!
    await waitFor(() => expect(frame.scrollWidth).toBeGreaterThan(frame.clientWidth))
    const titleLeft = title.getBoundingClientRect().left
    const addedLeft = added.getBoundingClientRect().left
    frame.scrollLeft = 200
    await waitFor(() => expect(added.getBoundingClientRect().left).toBeLessThan(addedLeft - 100))
    await expect(title.getBoundingClientRect().left).toBeCloseTo(titleLeft, 0)
  },
}
