import { useEffect, useRef, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { Button, Skeleton, Tabs, Text } from '@mantine/core'
import { IconBook } from '../../lib/icons'
import { PageBar } from './PageBar'
import { PageHeader } from './PageHeader'
import { ProgressBar } from './ProgressBar'
import { SurfaceFrame } from './SurfaceFrame'
import { Thumb } from './Thumb'

const TABS = [
  { value: 'details', label: 'Details' },
  { value: 'chapters', label: 'Chapters', count: 64 },
  { value: 'files', label: 'Files', count: 57 },
]

/** What a tab holds, after a moment of placeholders when it has to load. */
function Content({ of, loads }: { of: string; loads: boolean }) {
  const [ready, setReady] = useState(!loads)
  useEffect(() => {
    if (ready) return
    const timer = window.setTimeout(() => setReady(true), 200)
    return () => window.clearTimeout(timer)
  }, [ready])
  return ready ? <Text mih={of === 'files' ? 40 : 2400}>What {of} holds</Text> : <Skeleton h={80} />
}

function Page({
  title,
  full = false,
  loads = false,
  above = 0,
  width,
  dir,
  onOpen,
}: {
  title: string
  /** Tabs, a cover, a reading and an action, rather than only the title. */
  full?: boolean
  /** Every tab after the first shows placeholders before its content. */
  loads?: boolean
  /** Space over the header, for a page whose tabs start below the window. */
  above?: number
  width?: number
  dir?: 'rtl'
  onOpen?: (value: string) => void
}) {
  const row = useRef<HTMLDivElement>(null)
  const header = useRef<HTMLDivElement>(null)
  const [tab, setTab] = useState('details')
  const open = (value: string) => {
    onOpen?.(value)
    setTab(value)
  }
  return (
    <div dir={dir} style={{ width, padding: 20 }}>
      <SurfaceFrame data-page-bar>
        {full ? (
          <PageBar
            title={title}
            cover={<Thumb src="/api/v1/mediacover/1/cover.jpg" size="sm" />}
            tabs={TABS}
            value={tab}
            onChange={open}
            watch={row}
            meta={
              <>
                25 / 64
                <ProgressBar kind="read" value={25} max={64} className="page-bar-progress" />
              </>
            }
            actions={
              <Button size="xs" leftSection={<IconBook size={16} />}>
                Continue reading Ch. 26
              </Button>
            }
          />
        ) : (
          <PageBar title={title} watch={header} />
        )}
        <div style={{ height: above }} />
        <PageHeader ref={header} title={title} />
        {full ? (
          <Tabs
            value={tab}
            onChange={(value) => value && open(value)}
            keepMounted={false}
            variant="unstyled"
            classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
          >
            <Tabs.List ref={row}>
              {TABS.map((t) => (
                <Tabs.Tab key={t.value} value={t.value}>
                  {t.label}
                </Tabs.Tab>
              ))}
            </Tabs.List>
            {TABS.map((t) => (
              <Tabs.Panel key={t.value} value={t.value}>
                <Content of={t.value} loads={loads && t.value !== 'details'} />
              </Tabs.Panel>
            ))}
          </Tabs>
        ) : (
          <Text mih={2400}>The works</Text>
        )}
      </SurfaceFrame>
    </div>
  )
}

const meta = {
  component: Page,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { title: 'Lanterns Over Kasumi', full: true },
  beforeEach: () => {
    window.scrollTo(0, 0)
    return () => window.scrollTo(0, 0)
  },
} satisfies Meta<typeof Page>

export default meta
type Story = StoryObj<typeof meta>

const boxOf = (root: HTMLElement) => root.querySelector<HTMLElement>('.page-bar-box')!
const scrolled = async (root: HTMLElement) => {
  window.scrollTo(0, 600)
  await waitFor(() => expect(boxOf(root)).toHaveAttribute('data-shown'))
}

/** Hidden and out of reach at the top; in once the page's own tabs have gone; a tab opens at its start. */
export const Everything: Story = {
  args: { onOpen: fn() },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const box = boxOf(canvasElement)
    await expect(box).toHaveAttribute('inert')
    await expect(box).not.toBeVisible()
    await userEvent.tab()
    await expect(canvas.getByRole('tab', { name: 'Details' })).toHaveFocus()

    await scrolled(canvasElement)
    await expect(box).toBeVisible()
    const nav = within(box).getByRole('navigation', { name: 'Lanterns Over Kasumi' })
    await expect(within(nav).getByRole('button', { name: /^Details/ })).toHaveAttribute('aria-current', 'page')

    await userEvent.click(within(nav).getByRole('button', { name: /^Chapters/ }))
    await expect(args.onOpen).toHaveBeenCalledWith('chapters')
    const panel = await canvas.findByRole('tabpanel', { name: 'Chapters' })
    await waitFor(() => expect(panel).toHaveFocus())
    await expect(box).toHaveAttribute('data-shown')
    await expect(panel.getBoundingClientRect().top).toBeLessThan(80)

    // Too short to stay scrolled: the page's own tabs are back, and the focus is on the open one.
    await userEvent.click(within(nav).getByRole('button', { name: /^Files/ }))
    await waitFor(() => expect(canvas.getByRole('tab', { name: 'Files' })).toHaveFocus())
    await waitFor(() => expect(box).not.toHaveAttribute('data-shown'))
  },
}

/** Placeholders are shorter than the list they stand for, and must not pull the page back to its header. */
export const ATabThatLoads: Story = {
  args: { loads: true },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await scrolled(canvasElement)
    const box = boxOf(canvasElement)
    await userEvent.click(within(box).getByRole('button', { name: /^Chapters/ }))
    const panel = await canvas.findByRole('tabpanel', { name: 'Chapters' })
    await expect(panel.getBoundingClientRect().top).toBeLessThan(80)
    await expect(await canvas.findByText('What chapters holds')).toBeVisible()
    await waitFor(() => expect(panel.style.minHeight).toBe(''))
    await expect(panel.getBoundingClientRect().top).toBeLessThan(80)
    await expect(box).toHaveAttribute('data-shown')
  },
}

/** One jump can take the page's tabs from below the window to above it. */
export const JumpedPast: Story = {
  args: { above: 1500 },
  play: async ({ canvasElement }) => {
    await expect(boxOf(canvasElement)).not.toHaveAttribute('data-shown')
    window.scrollTo(0, 2400)
    await waitFor(() => expect(boxOf(canvasElement)).toHaveAttribute('data-shown'))
  },
}

export const OnlyTheTitle: Story = {
  args: { full: false, title: 'Aoi Mizuhara' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await scrolled(canvasElement)
    await userEvent.click(within(boxOf(canvasElement)).getByRole('button', { name: 'Aoi Mizuhara, back to the top' }))
    await waitFor(() => expect(window.scrollY).toBe(0))
    await waitFor(() => expect(boxOf(canvasElement)).not.toHaveAttribute('data-shown'))
    // The button is gone with the bar, so the focus is on the title it led to.
    await waitFor(() => expect(canvas.getByRole('heading', { level: 1 })).toHaveFocus())
  },
}

/** A phone's width keeps the name and the action, and cuts the name rather than the action. */
export const Narrow: Story = {
  args: { width: 360, title: 'Grave Robber of the Seventh Hall and the Lanterns Over Kasumi' },
  play: async ({ canvasElement }) => {
    await scrolled(canvasElement)
    const box = boxOf(canvasElement)
    await expect(within(box).queryByRole('navigation')).toBeNull()
    const action = within(box).getByRole('button', { name: /Continue reading/ })
    await expect(action.getBoundingClientRect().right).toBeLessThanOrEqual(box.getBoundingClientRect().right)
    await expect(action.scrollWidth).toBeLessThanOrEqual(action.clientWidth)
  },
}

export const RightToLeft: Story = {
  args: { dir: 'rtl', title: 'فوانيس فوق كاسومي' },
  play: async ({ canvasElement }) => {
    await scrolled(canvasElement)
    const box = boxOf(canvasElement)
    const title = within(box).getByText('فوانيس فوق كاسومي')
    const nav = within(box).getByRole('navigation')
    await expect(title.getBoundingClientRect().left).toBeGreaterThan(nav.getBoundingClientRect().right)
  },
}

export const Paper: Story = {
  globals: { background: 'paper' },
  play: async ({ canvasElement }) => {
    await scrolled(canvasElement)
    await expect(getComputedStyle(boxOf(canvasElement)).backgroundImage).toContain('feTurbulence')
  },
}
