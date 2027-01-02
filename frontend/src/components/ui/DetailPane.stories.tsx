import { memo, useCallback, useMemo, useRef, useState, type ReactNode } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { Badge, Checkbox, Pagination, Stack, Table, Text, TextInput } from '@mantine/core'
import { expectPicked } from '../../../.storybook/selectionBar'
import { catalogue } from '../../../.storybook/mocks/shared'
import { onPhone, scrollByHand } from '../../../.storybook/phone'
import { IconDownload, IconEyeOff, IconRefresh, IconTrash } from '../../lib/icons'
import { listRow, useListKeys, type ListPane, type ListRowState } from '../../lib/useListKeys'
import { DetailPane, type DetailPaneProps } from './DetailPane'
import { ListToolbar } from './ListToolbar'
import { Menu } from './Menu'
import { Panel } from './Panel'
import { SelectionBar } from './SelectionBar'
import { SeriesLine } from './SeriesLine'
import { SurfaceFrame } from './SurfaceFrame'
import { WorkColumns } from './WorkColumns'

const meta = {
  component: DetailPane,
  tags: ['ai-generated'],
  args: { opened: true, itemKey: 1, label: 'File details', onClose: fn() },
  render: (args) => <One {...args} />,
} satisfies Meta<typeof DetailPane>

export default meta
type Story = StoryObj<typeof meta>

const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

const damaged = {
  head: { cover: null, title: 'Lanterns Over Kasumi', line: 'Chapter 12, 48.2 MB', to: '/series/1' },
  lead: {
    title: 'Two pages can not be read.',
    text: 'A replacement is on MangaDex. The file stays until the new one is in place.',
    action: { label: 'Replace', icon: IconRefresh, careful: true, onRun: fn() },
    second: { label: 'Ignore', icon: IconEyeOff, onRun: fn() },
    menu: <Menu.Item>Scan again</Menu.Item>,
  },
  facts: [
    { label: 'Status', value: <Badge variant="light">Damaged</Badge> },
    { label: 'File', path: '/library/Lanterns Over Kasumi/Lanterns Over Kasumi v02 ch012 (2022) (Digital).cbz' },
    {
      label: 'Pages',
      dots: [
        { tone: 'ok', label: '46 read' },
        { tone: 'danger', label: '2 damaged' },
      ],
    },
  ],
  foot: { at: 2, total: 7255, onStep: fn(), previous: 'Previous file', next: 'Next file' },
} satisfies Partial<DetailPaneProps>

/** A page around one panel, whose width a story can change while the panel is open. */
function One({ width = 1240, tall = 600, onClose, ...props }: DetailPaneProps & { width?: number; tall?: number }) {
  const [opened, setOpened] = useState(props.opened)
  const [wide, setWide] = useState(width)
  return (
    <div style={{ width: wide, maxWidth: wide > 1200 ? undefined : '100%' }}>
      <SurfaceFrame pageStyle="operational" data-page-bar>
        <button type="button" onClick={() => setWide(wide > 1200 ? 900 : 1240)}>
          Change the width
        </button>
        <WorkColumns>
          <Panel mih={tall}>
            <Text>The list</Text>
          </Panel>
          <DetailPane
            {...props}
            opened={opened}
            onClose={() => {
              onClose()
              setOpened(false)
            }}
          />
        </WorkColumns>
      </SurfaceFrame>
    </div>
  )
}

export const Beside: Story = {
  args: damaged,
  play: async ({ args, canvas, userEvent }) => {
    const pane = await canvas.findByRole('region', { name: 'File details' })
    await expect(pane.getBoundingClientRect().width).toBe(384)
    await expect(within(pane).getByText('2 of 7,255')).toBeVisible()
    await userEvent.click(within(pane).getByRole('button', { name: 'Next file' }))
    await expect(args.foot!.onStep).toHaveBeenCalledWith(1)
    await userEvent.click(within(pane).getByRole('button', { name: 'Close' }))
    await expect(args.onClose).toHaveBeenCalledOnce()
    await expect(canvas.queryByRole('region')).toBeNull()
  },
}

export const AsADrawer: Story = {
  args: damaged,
  render: (args) => <One {...args} width={900} />,
  play: async ({ args, canvasElement, userEvent }) => {
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'File details' })
    await expect(within(drawer).getByRole('button', { name: 'Replace' })).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
  },
}

export const AsASheet: Story = {
  ...onPhone(),
  args: damaged,
  render: (args) => <One {...args} width={390} />,
  play: async ({ canvasElement }) => {
    const sheet = await body(canvasElement).findByRole('dialog', { name: 'File details' })
    await waitFor(() => expect(Math.round(sheet.getBoundingClientRect().bottom)).toBe(window.innerHeight))
    await expect(sheet.getBoundingClientRect().width).toBe(390)
    await expect(sheet.getBoundingClientRect().height).toBeLessThan(window.innerHeight * 0.9)
  },
}

/** The head shows what the row knew. */
export const Loading: Story = {
  args: { ...damaged, loading: true },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'Lanterns Over Kasumi' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Replace' })).toBeNull()
  },
}

const retry = fn()
export const Failed: Story = {
  args: { ...damaged, failed: { title: "Couldn't load this file", error: new Error('The server did not answer'), onRetry: retry } },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('alert')).toHaveTextContent("Couldn't load this file")
    await userEvent.click(canvas.getByRole('button', { name: 'Retry' }))
    await expect(retry).toHaveBeenCalledOnce()
  },
}

const Lines = ({ count }: { count: number }) => (
  <Stack gap="xs">
    {Array.from({ length: count }, (_, i) => (
      <Text key={i} size="sm">
        Page {i + 1}, 1,350 by 1,920
      </Text>
    ))}
  </Stack>
)

/** The head and the foot stay, the panel is never taller than the window, and it stays while the list scrolls. */
export const LongContent: Story = {
  args: { ...damaged, children: <Lines count={60} /> },
  render: (args) => <One {...args} tall={2600} />,
  play: async ({ canvas }) => {
    const pane = await canvas.findByRole('region', { name: 'File details' })
    const scroll = pane.querySelector('.detail-pane-scroll')!
    await expect(pane.offsetHeight).toBeLessThan(window.innerHeight)
    await expect(scroll.scrollHeight).toBeGreaterThan(scroll.clientHeight)
    const foot = within(pane).getByRole('button', { name: 'Next file' })
    await expect(foot.getBoundingClientRect().bottom).toBeLessThanOrEqual(window.innerHeight)

    await scrollByHand(900)
    // 16 px under the page bar, and as far from the window's bottom.
    await expect(pane.getBoundingClientRect().top).toBe(64)
    await expect(Math.round(pane.getBoundingClientRect().bottom)).toBe(window.innerHeight - 16)
    await expect(foot.getBoundingClientRect().bottom).toBeLessThan(window.innerHeight - 16)
  },
}

/** Escape asks first, and the text is still there when the panel becomes a drawer. */
export const TypedText: Story = {
  args: { ...damaged, children: <TextInput label="Search the sources" /> },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const page = body(canvasElement)
    const field = await canvas.findByRole('textbox', { name: 'Search the sources' })
    await userEvent.type(field, 'Kasumi')
    await userEvent.keyboard('{Escape}')
    await userEvent.click(await page.findByRole('button', { name: 'Keep editing' }))
    await waitFor(() => expect(page.queryByText('Discard what you typed?')).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
    await waitFor(() => expect(field).toHaveFocus())

    // The window gets narrower without a press on the page, so the focus stays in the field.
    canvas.getByRole('button', { name: 'Change the width' }).click()
    const drawer = await page.findByRole('dialog', { name: 'File details' })
    await waitFor(() => expect(within(drawer).getByRole('textbox', { name: 'Search the sources' })).toHaveFocus())
    await expect(within(drawer).getByRole('textbox')).toHaveValue('Kasumi')

    await userEvent.keyboard('{Escape}')
    await expect(await page.findByText('Discard what you typed?')).toBeVisible()
    await userEvent.click(page.getByRole('button', { name: 'Keep editing' }))
    await waitFor(() => expect(page.queryByText('Discard what you typed?')).toBeNull())
    await waitFor(() => expect(within(drawer).getByRole('textbox')).toHaveFocus())

    canvas.getByRole('button', { name: 'Change the width', hidden: true }).click()
    const pane = await canvas.findByRole('region', { name: 'File details' })
    await expect(within(pane).getByRole('textbox')).toHaveValue('Kasumi')
    await waitFor(() => expect(within(pane).getByRole('textbox')).toHaveFocus())
    await userEvent.keyboard('{Escape}')
    await userEvent.click(await page.findByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
  },
}

/** The provider sets the direction when it mounts, so a story turns it round after that. */
const rightToLeft = () => {
  document.documentElement.dir = 'rtl'
}
const ltr = () => () => {
  document.documentElement.dir = 'ltr'
}

export const RightToLeft: Story = {
  args: damaged,
  beforeEach: ltr,
  play: async ({ canvas }) => {
    rightToLeft()
    const pane = await canvas.findByRole('region', { name: 'File details' })
    const close = within(pane).getByRole('button', { name: 'Close' }).getBoundingClientRect()
    await expect(close.left - pane.getBoundingClientRect().left).toBeLessThan(20)
  },
}

/* A whole list, put together as a page does. */

interface FileRow {
  id: number
  title: string
  chapter: number
  size: string
  problem: string
}
const PROBLEMS = ['Damaged image', 'Duplicate', 'Not linked', 'Missing']
const files: FileRow[] = Array.from({ length: 34 }, (_, i) => ({
  id: i + 1,
  title: catalogue[i % catalogue.length].title,
  chapter: i + 1,
  size: `${20 + i} MB`,
  problem: PROBLEMS[i % PROBLEMS.length],
}))
const PAGE = 12
const drawn = fn()
const loaded = fn()
const ignored = fn()
const deleted = fn()

const Row = memo(function Row({
  file,
  row,
  ticked,
  onTick,
}: {
  file: FileRow
  row: ListRowState
  ticked: boolean
  onTick: (id: number, on: boolean) => void
}) {
  drawn(file.id)
  return (
    <Table.Tr {...listRow(file.id, row)} data-selected={ticked || undefined}>
      <Table.Td w={40}>
        <Checkbox
          aria-label={`Select chapter ${file.chapter}`}
          checked={ticked}
          onChange={(e) => onTick(file.id, e.currentTarget.checked)}
        />
      </Table.Td>
      <Table.Td>
        <SeriesLine title={file.title} link={false} coverUrl={null} meta={[`Chapter ${file.chapter}`, file.size]} />
      </Table.Td>
      <Table.Td w={160}>
        <Badge variant="light" color="var(--warn)">
          {file.problem}
        </Badge>
      </Table.Td>
    </Table.Tr>
  )
})

function Files({ width = 1240, side }: { width?: number; side?: ReactNode }) {
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [picked, setPicked] = useState<number | null>(null)
  const [ticked, setTicked] = useState<ReadonlySet<number>>(new Set())
  const [gone, setGone] = useState<ReadonlySet<number>>(new Set())
  const found = useMemo(
    () => files.filter((f) => !gone.has(f.id) && f.title.toLowerCase().includes(search.toLowerCase())),
    [gone, search],
  )
  const pages = Math.ceil(found.length / PAGE)
  const rows = found.slice((page - 1) * PAGE, page * PAGE)
  const pane = useRef<ListPane>(null)
  const list = useListKeys({
    keys: rows.map((f) => f.id),
    picked,
    onPick: setPicked,
    onEdge: (by) => {
      if (page + by < 1 || page + by > pages) return false
      setPage(page + by)
    },
    pane,
  })
  // The picked file may be on another page than the one on screen.
  const [last, setLast] = useState<FileRow | null>(null)
  const file = files.find((f) => f.id === picked) ?? last
  if (file !== last) setLast(file)
  const at = found.findIndex((f) => f.id === picked)
  const lastLoaded = useRef<number | null>(null)
  if (list.settled !== null && list.settled !== lastLoaded.current) {
    lastLoaded.current = list.settled
    loaded(list.settled)
  }

  const tick = useCallback(
    (id: number, on: boolean) =>
      setTicked((now) => {
        const next = new Set(now)
        if (on) next.add(id)
        else next.delete(id)
        return next
      }),
    [],
  )
  const deletes = file?.problem === 'Duplicate'
  return (
    <div style={{ width, maxWidth: width > 1200 ? undefined : '100%' }}>
      <SurfaceFrame pageStyle="operational">
        <WorkColumns side={side}>
          <Stack>
            <ListToolbar
              label="Search and filter files"
              search={{
                value: search,
                onChange: (value) => {
                  setSearch(value)
                  setPage(1)
                },
                onClear: () => setSearch(''),
                placeholder: 'Search series',
              }}
              count={`${found.length} files`}
              shown={found.length}
            />
            <Panel p={0} className="table-panel">
              <Table className="panel-table" layout="fixed" aria-label="Files">
                <Table.Tbody {...list.listProps}>
                  {rows.map((f) => (
                    <Row key={f.id} file={f} row={list.rowState(f.id)} ticked={ticked.has(f.id)} onTick={tick} />
                  ))}
                </Table.Tbody>
              </Table>
            </Panel>
            <Pagination value={page} onChange={setPage} total={pages} />
          </Stack>
          <DetailPane
            ref={pane}
            opened={picked !== null}
            itemKey={picked}
            label="File details"
            onClose={() => setPicked(null)}
            returnFocus={list.focus}
            loading={list.settled !== picked}
            head={file ? { cover: null, title: file.title, line: `Chapter ${file.chapter}, ${file.size}` } : undefined}
            lead={{
              title: file && `${file.problem}.`,
              action: deletes
                ? {
                    label: 'Delete the copy',
                    icon: IconTrash,
                    danger: true,
                    onRun: () => {
                      deleted(picked)
                      setGone((now) => new Set(now).add(picked!))
                    },
                  }
                : { label: 'Ignore', icon: IconEyeOff, onRun: () => ignored(picked) },
              second: { label: 'Download again', icon: IconDownload, onRun: () => {} },
            }}
            facts={file ? [{ label: 'File', path: `/library/${file.title}/${file.title} ch${file.chapter}.cbz` }] : []}
            foot={{
              at: at < 0 ? undefined : at + 1,
              total: found.length,
              onStep: list.step,
              previous: 'Previous file',
              next: 'Next file',
            }}
          >
            <Lines count={3} />
          </DetailPane>
        </WorkColumns>
        <SelectionBar
          open={ticked.size > 0}
          label="Selected files"
          count={ticked.size}
          all={{ label: 'All on this page', pressed: false, onToggle: () => {} }}
          actions={[{ key: 'scan', label: 'Scan again', icon: IconRefresh, onRun: () => {} }]}
          onClose={() => setTicked(new Set())}
        />
      </SurfaceFrame>
    </div>
  )
}

/** The app's shell gives the selection bar its column. */
const column = () => {
  document.body.style.setProperty('--app-shell-padding', '16px')
  return () => {
    document.body.style.removeProperty('--app-shell-padding')
  }
}
const wide = { render: () => <Files side={<Panel p="md">Scheduled</Panel>} />, beforeEach: column }
const rowOf = (canvas: ReturnType<typeof within>, chapter: number) =>
  canvas.getByRole('checkbox', { name: `Select chapter ${chapter}` }).closest('tr')!
const clearCounts = () => {
  for (const count of [drawn, loaded, ignored, deleted]) count.mockClear()
}

/** From the list alone: pick, walk to the next page, tick, act, and close in the right order. */
export const AWholeList: Story = {
  ...wide,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Files' })
    await expect(canvas.getByText('Scheduled')).toBeVisible()
    const tall = rowOf(canvas, 5).offsetHeight

    await userEvent.click(within(rowOf(canvas, 1)).getByText('Chapter 1'))
    const pane = await canvas.findByRole('region', { name: 'File details' })
    await expect(canvas.getByText('Scheduled')).not.toBeVisible()
    await expect(rowOf(canvas, 1)).toHaveFocus()
    await expect(rowOf(canvas, 1)).toHaveAttribute('aria-current', 'true')
    await expect(rowOf(canvas, 5).offsetHeight).toBe(tall)

    clearCounts()
    await userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(within(pane).getByText('2 of 34')).toBeVisible())
    await expect(rowOf(canvas, 2)).toHaveFocus()
    // Only the two rows the pick moved between.
    await expect(new Set(drawn.mock.calls.map(([id]) => id))).toEqual(new Set([1, 2]))

    // Its main action deletes, so Enter only leads there.
    await waitFor(() => expect(within(pane).getByRole('button', { name: 'Delete the copy' })).toBeVisible())
    await userEvent.keyboard('{Enter}')
    await expect(within(pane).getByRole('button', { name: 'Delete the copy' })).toHaveFocus()
    await expect(deleted).not.toHaveBeenCalled()

    rowOf(canvas, 2).focus()
    await userEvent.keyboard('{End}{ArrowDown}')
    await waitFor(() => expect(rowOf(canvas, 13)).toHaveFocus())
    await waitFor(() => expect(within(pane).getByText('13 of 34')).toBeVisible())
    await waitFor(() => expect(within(pane).getByRole('button', { name: 'Ignore' })).toBeVisible())
    await userEvent.keyboard('{Enter}')
    await expect(ignored).toHaveBeenCalledWith(13)

    // A tick is not a pick.
    await userEvent.click(canvas.getByRole('checkbox', { name: 'Select chapter 15' }))
    await expectPicked(canvasElement, '1 selected')
    await expect(within(pane).getByText('13 of 34')).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvas.queryByRole('region', { name: 'File details' })).toBeNull())
    await expectPicked(canvasElement, '1 selected')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvas.getByRole('checkbox', { name: 'Select chapter 15' })).not.toBeChecked())
  },
}

/** What the picked file's action took out leaves its place to the next one. */
export const TheRowGoesAway: Story = {
  ...wide,
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('table', { name: 'Files' })
    await userEvent.click(within(rowOf(canvas, 2)).getByText('Chapter 2'))
    const pane = await canvas.findByRole('region', { name: 'File details' })
    await userEvent.click(within(pane).getByRole('button', { name: 'Delete the copy' }))
    await waitFor(() => expect(canvas.queryByRole('checkbox', { name: 'Select chapter 2' })).toBeNull())
    await userEvent.click(within(pane).getByRole('button', { name: 'Next file' }))
    await waitFor(() => expect(rowOf(canvas, 3)).toHaveAttribute('aria-current', 'true'))
    await userEvent.click(within(pane).getByRole('button', { name: 'Close' }))
    await waitFor(() => expect(rowOf(canvas, 3)).toHaveFocus())
  },
}

/** Where the panel would cover the list, the arrows only move the focus, and Enter opens it. */
export const AWholeListInADrawer: Story = {
  render: () => <Files width={900} />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Files' })
    rowOf(canvas, 1).focus()
    await userEvent.keyboard('{ArrowDown}{ArrowDown}')
    await expect(rowOf(canvas, 3)).toHaveFocus()
    await expect(body(canvasElement).queryByRole('dialog')).toBeNull()
    await userEvent.keyboard('{Enter}')
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'File details' })
    await userEvent.click(within(drawer).getByRole('button', { name: 'Next file' }))
    await waitFor(() => expect(within(drawer).getByText('4 of 34')).toBeVisible())
    await userEvent.click(within(drawer).getByRole('button', { name: 'Close' }))
    await waitFor(() => expect(rowOf(canvas, 4)).toHaveFocus())
  },
}

export const AWholeListOnAPhone: Story = {
  ...onPhone(),
  render: () => <Files width={390} />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Files' })
    await userEvent.click(within(rowOf(canvas, 1)).getByText('Chapter 1'))
    await expect(await body(canvasElement).findByRole('dialog', { name: 'File details' })).toBeVisible()
  },
}

export const AWholeListRightToLeft: Story = {
  ...wide,
  beforeEach: ltr,
  play: async ({ canvas, userEvent }) => {
    rightToLeft()
    await canvas.findByRole('table', { name: 'Files' })
    await userEvent.click(within(rowOf(canvas, 1)).getByText('Chapter 1'))
    await userEvent.keyboard('{ArrowDown}{ArrowLeft}{ArrowRight}')
    await waitFor(() => expect(rowOf(canvas, 2)).toHaveAttribute('aria-current', 'true'))
  },
}
