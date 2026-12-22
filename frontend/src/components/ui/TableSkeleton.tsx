import { Skeleton, Table } from '@mantine/core'
import { Panel } from './Panel'

const WIDTHS = ['72%', '48%', '60%', '38%', '54%', '66%']

/**
 * A ruled table's outline while its rows load. Same panel and row height as the real one, so nothing
 * moves when data lands. On a phone, where tables stack each row into lines, it keeps two columns
 * instead of a grid cut off at the edge.
 */
export function TableSkeleton({
  columns,
  rows = 6,
  rowHeight,
}: {
  columns: number
  rows?: number
  /** The loaded rows' height when they are taller than a text line (a cover thumb, two lines). */
  rowHeight?: number
}) {
  return (
    <Panel p={0} className="table-panel table-skeleton" aria-hidden>
      <Table className="panel-table" verticalSpacing="sm">
        <Table.Thead>
          <Table.Tr>
            {Array.from({ length: columns }, (_, c) => (
              <Table.Th key={c}>
                <Skeleton h={8} w={c === 0 ? 64 : 44} />
              </Table.Th>
            ))}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {Array.from({ length: rows }, (_, r) => (
            <Table.Tr key={r} h={rowHeight}>
              {Array.from({ length: columns }, (_, c) => (
                <Table.Td key={c}>
                  <Skeleton h={10} w={WIDTHS[(r + c * 2) % WIDTHS.length]} />
                </Table.Td>
              ))}
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Panel>
  )
}
