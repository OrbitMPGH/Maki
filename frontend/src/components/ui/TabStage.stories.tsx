import { useEffect, useState, type ReactNode } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { Stack, Tabs, Text } from '@mantine/core'
import { setA11yPref } from '../../lib/a11yPrefs'
import { retryableLazy } from '../../lib/retryableLazy'
import { SkeletonRows } from './ListState'
import { TabStage } from './TabStage'

const TITLES: Record<string, string[]> = {
  queue: ['Ch. 12 of Lanterns Over Kasumi', 'Ch. 13 of Lanterns Over Kasumi', 'Vol. 3 of The Tide Clerk'],
  history: ['Downloaded Ch. 11', 'Downloaded Ch. 10', 'Failed Ch. 9', 'Downloaded Ch. 8', 'Downloaded Ch. 7', 'Downloaded Ch. 6'],
  upgrades: ['A better copy of Ch. 4'],
}

function Rows({ of }: { of: string }) {
  return (
    <Stack gap="xs">
      {TITLES[of].map((title) => (
        <Text key={title}>{title}</Text>
      ))}
    </Stack>
  )
}

/** Placeholders for this long, then the rows. */
function Late({ of, ms }: { of: string; ms: number }) {
  const [ready, setReady] = useState(false)
  useEffect(() => {
    const timer = window.setTimeout(() => setReady(true), ms)
    return () => window.clearTimeout(timer)
  }, [ms])
  return ready ? <Rows of={of} /> : <SkeletonRows rows={4} />
}

const Chunk = retryableLazy(
  () =>
    new Promise<{ default: () => ReactNode }>((resolve) =>
      window.setTimeout(() => resolve({ default: () => <Rows of="history" /> }), 120),
    ),
)

function Broken(): ReactNode {
  throw new Error('A story of a tab that fails')
}

const KINDS = {
  quick: () => <Rows of="history" />,
  slow: () => <Late of="history" ms={900} />,
  soon: () => <Late of="history" ms={120} />,
  chunk: () => <Chunk />,
  failing: () => <Broken />,
}

function Page({ kind }: { kind: keyof typeof KINDS }) {
  const [tab, setTab] = useState('queue')
  return (
    <Tabs
      value={tab}
      onChange={(value) => value && setTab(value)}
      variant="unstyled"
      classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
    >
      <Tabs.List>
        <Tabs.Tab value="queue">Queue</Tabs.Tab>
        <Tabs.Tab value="history">History</Tabs.Tab>
        <Tabs.Tab value="upgrades">Upgrades</Tabs.Tab>
      </Tabs.List>
      <TabStage panel value={tab}>
        {tab === 'history' ? KINDS[kind]() : <Rows of={tab} />}
      </TabStage>
    </Tabs>
  )
}

const meta = {
  component: Page,
  tags: ['ai-generated'],
} satisfies Meta<typeof Page>

export default meta
type Story = StoryObj<typeof meta>

const states = (root: HTMLElement) => [...root.querySelectorAll<HTMLElement>('[data-tab-body]')].map((body) => body.dataset.tabBody)

/** The new body has its rows at once: the two cross-fade. */
export const Quick: Story = {
  args: { kind: 'quick' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await expect(canvas.getByRole('tab', { name: 'History' })).toHaveAttribute('aria-selected', 'true')
    await expect(await canvas.findByRole('tabpanel', { name: 'History' })).toHaveTextContent('Downloaded Ch. 11')
    await waitFor(() => expect(states(canvasElement)).toEqual(['here']))
  },
}

/** The old rows stay until the new ones are there. The placeholders are never seen. */
export const LoadsSoon: Story = {
  args: { kind: 'soon' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await waitFor(() => expect(states(canvasElement)).toEqual(['here']))
    await expect(canvas.getByRole('tabpanel')).toHaveTextContent('Downloaded Ch. 11')
  },
}

/** After 200 ms the placeholders take over. */
export const Slow: Story = {
  args: { kind: 'slow' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await waitFor(() => expect(canvasElement.querySelector('[data-tab-body="here"] .mantine-Skeleton-root')).not.toBeNull())
    await expect(await canvas.findByText('Downloaded Ch. 11')).toBeVisible()
  },
}

/** A chunk on its way counts as waiting. */
export const LoadsAChunk: Story = {
  args: { kind: 'chunk' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await expect(await canvas.findByText('Downloaded Ch. 11')).toBeVisible()
    await waitFor(() => expect(states(canvasElement)).toEqual(['here']))
  },
}

/** The other tabs still open. */
export const Fails: Story = {
  args: { kind: 'failing' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
    await userEvent.click(canvas.getByRole('tab', { name: 'Upgrades' }))
    await waitFor(() => expect(states(canvasElement)).toEqual(['here']))
    await expect(canvas.getByRole('tabpanel')).toHaveTextContent('A better copy of Ch. 4')
  },
}

/** Three presses in a row: only the last one is left. */
export const LastPressWins: Story = {
  args: { kind: 'slow' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await userEvent.click(canvas.getByRole('tab', { name: 'Upgrades' }))
    await userEvent.click(canvas.getByRole('tab', { name: 'Queue' }))
    await waitFor(() => expect(states(canvasElement)).toEqual(['here']))
    await expect(canvas.getByRole('tabpanel')).toHaveTextContent('Ch. 12 of Lanterns Over Kasumi')
  },
}

/** Reduced motion: a straight swap. */
export const ReducedMotion: Story = {
  args: { kind: 'quick' },
  beforeEach: () => {
    setA11yPref('reduceMotion', 'always')
    return () => setA11yPref('reduceMotion', 'system')
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(canvas.getByRole('tab', { name: 'History' }))
    await waitFor(() => expect(canvas.getByRole('tabpanel')).toHaveTextContent('Downloaded Ch. 11'))
    await expect(states(canvasElement)).toEqual(['here'])
  },
}
