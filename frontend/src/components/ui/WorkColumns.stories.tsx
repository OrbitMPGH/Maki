import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { Stack, Table, Text } from '@mantine/core'
import { IconClock, IconDatabase, IconHeartbeat } from '../../lib/icons'
import { catalogue } from '../../../.storybook/mocks/shared'
import { Panel } from './Panel'
import { SectionHeader } from './SectionHeader'
import { SeriesLine } from './SeriesLine'
import { SurfaceFrame } from './SurfaceFrame'
import { WorkColumns } from './WorkColumns'

const Checks = () => (
  <>
    <SectionHeader icon={IconHeartbeat} title="Checks" count={catalogue.length} />
    <Panel p={0} className="table-panel">
      <Table className="panel-table">
        <Table.Tbody>
          {catalogue.slice(0, 6).map((series) => (
            <Table.Tr key={series.id}>
              <Table.Td>
                <SeriesLine
                  seriesId={series.id}
                  title={`${series.title}, a title long enough that it needs the whole width of a page to stand on one line of its own`}
                  coverUrl={null}
                  meta={[series.author, series.status]}
                />
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Panel>
  </>
)

const Side = () => (
  <>
    <SectionHeader icon={IconClock} title="Scheduled" />
    <Panel p="md">
      <Stack gap="xs">
        <Text size="sm">Quick scan, in 4 hours</Text>
        <Text size="sm">Full scan, on Sunday</Text>
      </Stack>
    </Panel>
    <SectionHeader icon={IconDatabase} title="Cache" />
    <Panel p="md">
      <Text size="sm">1.4 GB of 4 GB</Text>
    </Panel>
  </>
)

function Page({ width, side = true, dir }: { width: number; side?: boolean; dir?: 'rtl' }) {
  return (
    <div dir={dir} style={{ width }}>
      <SurfaceFrame pageStyle="operational">
        <WorkColumns side={side && <Side />}>
          <Checks />
        </WorkColumns>
      </SurfaceFrame>
    </div>
  )
}

const meta = {
  component: Page,
  tags: ['ai-generated'],
  args: { width: 1240 },
} satisfies Meta<typeof Page>

export default meta
type Story = StoryObj<typeof meta>

const parts = (canvasElement: HTMLElement) => {
  const box = (name: string) => canvasElement.querySelector(`.work-columns-${name}`)!.getBoundingClientRect()
  return { main: box('main'), side: box('side') }
}

const rowHeight = (canvasElement: HTMLElement) =>
  Math.floor(canvasElement.querySelector('.panel-table tr')!.getBoundingClientRect().height)
/** A cover with 8 px above and below, and the line under the row. */
const ROW = 64

export const BesideEachOther: Story = {
  play: async ({ canvasElement }) => {
    const { main, side } = parts(canvasElement)
    await expect(side.width).toBe(384)
    await expect(side.left - main.right).toBe(28)
    await expect(side.top).toBe(main.top)
    await expect(rowHeight(canvasElement)).toBe(ROW)
  },
}

/** One pixel short of 75rem. */
export const Folded: Story = {
  args: { width: 1199 },
  play: async ({ canvasElement }) => {
    const { main, side } = parts(canvasElement)
    await expect(main.width).toBe(1199)
    await expect(side.width).toBe(1199)
    await expect(side.top - main.bottom).toBe(28)
  },
}

/** The main column has the page to itself, with rows as tall as they are beside a side column. */
export const NothingInTheSideColumn: Story = {
  args: { side: false },
  play: async ({ canvasElement }) => {
    const { main, side } = parts(canvasElement)
    await expect(main.width).toBe(1240)
    await expect(side.width).toBe(0)
    await expect(rowHeight(canvasElement)).toBe(ROW)
  },
}

/** With a larger text size the same page is too narrow for both. */
export const LargerText: Story = {
  beforeEach: () => {
    document.documentElement.style.setProperty('--font-scale', '1.25')
    return () => {
      document.documentElement.style.removeProperty('--font-scale')
    }
  },
  play: async ({ canvasElement }) => {
    const { main, side } = parts(canvasElement)
    await expect(side.top).toBeGreaterThan(main.bottom)
  },
}

export const RightToLeft: Story = {
  args: { dir: 'rtl' },
  play: async ({ canvasElement }) => {
    const { main, side } = parts(canvasElement)
    await expect(main.left - side.right).toBe(28)
  },
}
