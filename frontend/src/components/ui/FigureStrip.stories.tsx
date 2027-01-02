import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent, waitFor } from 'storybook/test'
import { IconBrandMark } from '../IconBrandMark'
import { IconAlertTriangle, IconBooks, IconCircleCheck, IconPlugConnected } from '../../lib/icons'
import { FigureStrip, type Figure } from './FigureStrip'

const meta = {
  component: FigureStrip,
  tags: ['ai-generated'],
  args: {
    figures: [
      { label: 'Queued', value: 12 },
      { label: 'Downloading', value: 3, tone: 'info' },
      { label: 'Completed', value: 1480, tone: 'ok' },
      { label: 'Failed', value: 0, tone: 'danger' },
    ],
  },
} satisfies Meta<typeof FigureStrip>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1,480')).toBeVisible()
    // A zero is dimmed rather than coloured: an empty "Failed" is good news.
    await waitFor(() => expect(canvas.getByText('Failed').closest('.figure-strip-item')).toHaveAttribute('data-zero', 'true'))
    await waitFor(() => expect(canvas.getByText('Downloading').closest('.figure-strip-item')).not.toHaveAttribute('data-zero'))
  },
}

export const Flush: Story = {
  args: { flush: true },
}

/** Stats: the change against the previous window as a chip, left off a zero. */
export const WithDelta: Story = {
  args: {
    deltaLabel: 'vs previous 30 days',
    figures: [
      { label: 'Chapters', value: 1284, delta: 0.12 },
      { label: 'Pages', value: 0, delta: -1 },
      { label: 'Time read', value: '14h 20m', delta: -0.08 },
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvas.getByText('+12%')).toHaveAttribute('title', 'vs previous 30 days'))
    await waitFor(() => expect(canvasElement.querySelectorAll('.figure-strip-delta')).toHaveLength(2))
  },
}

/** Taste: values formatted by the caller, a dash for nothing measured, and a hint line. */
export const FormattedWithHints: Story = {
  args: {
    figures: [
      { label: 'You finish', value: '62%', hint: '31 of 50 series' },
      { label: 'Typical chapter', value: '-', zero: true },
      { label: 'Biggest day', value: '24 chapters' },
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('31 of 50 series')).toBeVisible()
    await waitFor(() =>
      expect(canvas.getByText('Typical chapter').closest('.figure-strip-item')).toHaveAttribute('data-zero', 'true'),
    )
  },
}

export const Loading: Story = {
  args: { loading: true },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Completed')).toBeVisible()
    await expect(canvas.queryByText('1,480')).not.toBeInTheDocument()
  },
}

/** Figures that lead somewhere are real links. A zero and a figure without a target stay plain text. */
export const Links: Story = {
  args: {
    figures: [
      { label: 'Server issues', value: 14, tone: 'danger', to: '/health', action: 'Go to checks' },
      { label: 'Open file problems', value: 7255, tone: 'warn', to: '/health?tab=files', action: 'Show files' },
      { label: 'Failed', value: 0, tone: 'danger', to: '/activity', action: 'Show failed' },
      { label: 'Files scanned', value: 3763 },
    ],
  },
  play: async ({ canvas }) => {
    const link = await canvas.findByRole('link', { name: /^14\s*Server issues\s*, Go to checks$/ })
    await expect(link).toHaveAttribute('href', '/health')
    await expect(canvas.getAllByRole('link')).toHaveLength(2)
    await expect(canvas.queryByRole('button')).not.toBeInTheDocument()
  },
}

/** Cells about parts of the app: the icon and label over the number, with a state at the far end. */
export const States: Story = {
  args: {
    figures: [
      {
        label: 'Library',
        value: 8,
        hint: 'series without a source',
        to: '/library',
        action: 'Open library',
        status: { icon: IconBooks, signal: { icon: IconAlertTriangle, label: 'Look', color: 'var(--warn)' } },
      },
      {
        label: 'Connections',
        value: '3 of 3',
        hint: 'answered',
        status: { icon: IconPlugConnected, signal: { icon: IconCircleCheck, label: 'Fine', color: 'var(--ok)' } },
      },
    ],
  },
  play: async ({ canvas }) => {
    const link = await canvas.findByRole('link', { name: /^Library\s*Look\s*8\s*series without a source\s*, Open library$/ })
    const label = canvas.getByText('Library').getBoundingClientRect()
    await expect(label.bottom).toBeLessThanOrEqual(canvas.getByText('8').getBoundingClientRect().top)
    await expect(link).toHaveAttribute('href', '/library')
    await expect(canvas.getAllByText('Connections')).toHaveLength(1)
  },
}

function FilterStrip({ figures, startOn, ...rest }: { figures: Figure[]; startOn?: string } & Omit<Parameters<typeof FigureStrip>[0], 'figures'>) {
  const [on, setOn] = useState<string | undefined>(startOn)
  return (
    <FigureStrip
      {...rest}
      figures={figures.map((f) =>
        f.action
          ? { ...f, to: undefined, active: on === f.label, onPress: () => setOn(on === f.label ? undefined : f.label) }
          : f,
      )}
    />
  )
}

const library: Figure[] = [
  { label: 'Series', value: 89 },
  { label: 'Monitored', value: 9, tip: 'Series Maki keeps checking for new chapters.', action: 'Show series' },
  { label: 'On disk', value: 7158, tone: 'ok' },
  { label: 'Missing', value: 599, tone: 'warn', tip: "Chapters you want that aren't on disk yet.", action: 'Show series' },
]

const withShares: Figure[] = [
  library[0],
  { ...library[1], share: { value: 9, total: 89 } },
  { ...library[2], share: { value: 7158, total: 7757 } },
  { ...library[3], share: { value: 599, total: 7757 } },
]

/** Cells that filter the page. The one that is on stays tinted, and pressing it again turns it off. */
export const Filters: Story = {
  args: { figures: library },
  render: ({ figures }) => <FilterStrip figures={figures} startOn="Missing" />,
  play: async ({ canvas, canvasElement }) => {
    const strip = canvasElement.querySelector('.figure-strip')!
    const height = strip.getBoundingClientRect().height
    const missing = await canvas.findByRole('button', { name: /^599/ })
    await expect(missing).toHaveAttribute('aria-pressed', 'true')
    await userEvent.click(missing)
    await waitFor(() => expect(missing).toHaveAttribute('aria-pressed', 'false'))
    await expect(strip.getBoundingClientRect().height).toBe(height)
    await userEvent.click(missing)
    await waitFor(() => expect(missing).toHaveAttribute('aria-pressed', 'true'))
    await expect(strip.getBoundingClientRect().height).toBe(height)
  },
}

/** A neutral bar for the part of the whole. Exact: 7 of 3,763 is next to nothing. */
export const Shares: Story = {
  args: {
    figures: [
      { label: 'Files', value: 3763 },
      { label: 'Healthy', value: 3715, tone: 'ok', share: { value: 3715, total: 3763 } },
      { label: 'Missing', value: 41, tone: 'warn', share: { value: 41, total: 3763 } },
      { label: 'Damaged', value: 7, tone: 'danger', share: { value: 7, total: 3763 } },
      { label: 'Ignored', value: 0, share: { value: 0, total: 3763 } },
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Healthy')).toBeVisible()
    await expect(canvasElement.querySelectorAll('.figure-strip-share')).toHaveLength(4)
    await expect(canvasElement.querySelectorAll('.figure-strip-share .progress-bar[data-kind="share"]')).toHaveLength(4)
    // One share gives every cell the room, so the numbers stay on one line.
    const tops = [...canvasElement.querySelectorAll('.figure-strip-n')].map((n) => n.getBoundingClientRect().top)
    await expect(new Set(tops).size).toBe(1)
  },
}

/** Everything at once: a mark, tones, deltas, hints, tips, shares, a link, and a filter that is on. */
export const Everything: Story = {
  args: { figures: [] },
  render: () => (
    <FilterStrip
      deltaLabel="vs previous 30 days"
      startOn="Missing"
      figures={[
        {
          label: 'Server issues',
          value: 14,
          tone: 'danger',
          hint: '3 errors, 11 warnings',
          to: '/health',
          mark: (
            <span className="brand-mark empty-state-mark">
              <IconBrandMark mood="asking" size={40} />
            </span>
          ),
        },
        { label: 'Chapters', value: 1284, delta: 0.12, to: '/stats' },
        {
          ...library[3],
          hint: 'in 11 series',
          share: { value: 599, total: 7757 },
        },
        { label: 'Files scanned', value: 3763, hint: 'Last scan 5m ago' },
      ]}
    />
  ),
}

export const LoadingWithTargets: Story = {
  args: { loading: true, figures: withShares.map((f) => ({ ...f, onPress: undefined, to: '/library' })) },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Missing')).toBeVisible()
    await expect(canvas.queryByRole('link')).not.toBeInTheDocument()
    await expect(canvasElement.querySelectorAll('.figure-strip-share')).toHaveLength(3)
  },
}

export const FlushFilters: Story = {
  args: { figures: withShares },
  render: ({ figures }) => <FilterStrip flush figures={figures} startOn="Monitored" />,
}

/** Two columns, long labels and long numbers: the verb gives way before the number does. */
export const Phone: Story = {
  args: {
    figures: [
      { label: 'Heruntergeladene Kapitel', value: 1234567, action: 'Serien anzeigen', share: { value: 1234567, total: 1300000 } },
      { label: 'Überwacht', value: 9, action: 'Serien anzeigen', share: { value: 9, total: 89 } },
      { label: 'Lesezeit', value: '1.204 Std. 38 Min.', action: 'Öffnen' },
      { label: 'Fehlende Kapitel', value: 599, tone: 'warn', action: 'Serien anzeigen', share: { value: 599, total: 7757 } },
    ],
  },
  render: ({ figures }) => <FilterStrip figures={figures} startOn="Überwacht" />,
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}
