import type { Meta, StoryObj } from '@storybook/react-vite'
import type { ReactNode } from 'react'
import { ActionIcon, Badge, Button, Group } from '@mantine/core'
import { expect, fn } from 'storybook/test'
import { cover } from '../../../.storybook/mocks/api'
import { IconX } from '../../lib/icons'
import { ProgressBar } from './ProgressBar'
import { SeriesLine } from './SeriesLine'

const LONG = 'Grave Robber of the Seventh Hall and the Lanterns Over Kasumi, the Complete Collected Chapters Edition'

/** The spacing a list gives its rows; the line has none of its own. */
const Rows = ({ children, width = 460, dir }: { children: ReactNode; width?: number; dir?: 'rtl' }) => (
  <div dir={dir} style={{ display: 'grid', gap: 12, maxWidth: width, padding: 8 }}>
    {children}
  </div>
)

const pill = (
  <Badge size="sm" variant="light" color="var(--neutral)">
    2 chapters
  </Badge>
)

const meta = {
  component: SeriesLine,
  parameters: { layout: 'padded' },
  args: { seriesId: 1, title: 'Lanterns Over Kasumi', coverUrl: cover(1) },
} satisfies Meta<typeof SeriesLine>

export default meta
type Story = StoryObj<typeof meta>

/** Ranked lists, menus and search: the cover and the title. */
export const Small: Story = {
  render: () => (
    <Rows width={320}>
      <SeriesLine size="sm" lead="1" seriesId={1} title="Lanterns Over Kasumi" coverUrl={cover(1)} end="34 ch." />
      <SeriesLine size="sm" lead="2" seriesId={2} title={LONG} coverUrl={cover(2)} end="23 ch." />
      <SeriesLine size="sm" lead="3" seriesId={3} title="No cover" coverUrl={null} end="9 ch." />
      <SeriesLine size="sm" title="No longer in the library" coverUrl={null} />
    </Rows>
  ),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'Lanterns Over Kasumi' })).toHaveAttribute('href', '/series/1')
    await expect(canvas.queryByRole('link', { name: 'No longer in the library' })).toBeNull()
  },
}

/** Tables and lists: one line of facts, and a bar, pills or a time where the place has them. */
export const Medium: Story = {
  render: () => (
    <Rows>
      <SeriesLine seriesId={1} title="Lanterns Over Kasumi" coverUrl={cover(1)} meta={['Ch. 143', 'MangaDex']} end="3h ago" />
      <SeriesLine
        seriesId={2}
        title="The Ninth Kitchen"
        coverUrl={cover(2)}
        meta={['Ch. 101', 'MangaDex']}
        bar={<ProgressBar kind="working" value={11} max={18} moving={false} />}
        end="11/18"
      />
      <SeriesLine seriesId={3} title="Iron Petal Academy" coverUrl={cover(3)} meta={['Ch. 1-2']} pills={pill} />
      <SeriesLine
        seriesId={4}
        title="Under the Willow Gate"
        coverUrl={null}
        meta={['A release name that is far too long to stand on one line beside the rest [Group]']}
        keep="About 10m left"
      />
      <SeriesLine seriesId={5} title={LONG} coverUrl={cover(5)} meta={['Ch. 12']} end="yesterday" />
    </Rows>
  ),
  play: async ({ canvas }) => {
    // The fact marked to be kept is whole however long the ones before it are.
    const kept = await canvas.findByText('About 10m left')
    await expect(kept.scrollWidth).toBeLessThanOrEqual(kept.clientWidth + 1)
  },
}

const grab = fn()

/** Something to decide: the pills have a line of their own and the buttons stand at the end. */
export const Large: Story = {
  render: () => (
    <Rows width={640}>
      <SeriesLine
        size="lg"
        seriesId={1}
        title="Lanterns Over Kasumi"
        coverUrl={cover(1)}
        meta={['2019', 'All chapters', 'Rin, 2h ago']}
        pills={pill}
        end={
          <Group gap="xs" wrap="nowrap">
            <Button size="xs" variant="default">
              Decline
            </Button>
            <Button size="xs" onClick={grab}>
              Approve
            </Button>
          </Group>
        }
      />
      <SeriesLine size="lg" title={LONG} coverUrl={null} meta={['No link: this series is not in the library']} />
      <SeriesLine size="lg" title="No cover at all" meta={['The tracker sent none']} pills={pill} />
    </Rows>
  ),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const line = canvasElement.querySelector<HTMLElement>('.series-line')!
    const button = await canvas.findByRole('button', { name: 'Approve' })
    const link = canvas.getByRole('link', { name: 'Lanterns Over Kasumi' })
    const hit = (el: Element) => {
      const r = el.getBoundingClientRect()
      return el.ownerDocument.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)
    }
    // The link lies over the cover and the facts, and under the buttons.
    await expect(link.contains(hit(line.querySelector('.thumb')!))).toBe(true)
    await expect(link.contains(hit(line.querySelector('.series-line-meta')!))).toBe(true)
    await expect(button.contains(hit(button))).toBe(true)
    await userEvent.click(button)
    await expect(grab).toHaveBeenCalled()
  },
}

/** What was found is named first, and with more lines than the cover is tall the buttons stay by the title. */
export const LargeWithMore: Story = {
  render: () => (
    <Rows width={640}>
      <SeriesLine
        size="lg"
        title="Lanterns Over Kasumi"
        coverUrl={cover(1)}
        above={pill}
        meta={['Aya Mori', 'EN']}
        end={<Button size="xs">Link</Button>}
      >
        <p style={{ margin: '4px 0 0' }}>
          A lamplighter keeps the harbour lit for ships that stopped coming, until one of them answers. What it brings back is
          older than the town, and it knows her name.
        </p>
      </SeriesLine>
      <SeriesLine size="lg" seriesId={2} title={LONG} coverUrl={cover(2)} beside={pill} meta={['More than one title matches']} />
      <SeriesLine size="lg" seriesId={3} title="Iron Petal Academy" beside={pill} meta={['No match found']} />
    </Rows>
  ),
  play: async ({ canvas, canvasElement }) => {
    const line = canvasElement.querySelector<HTMLElement>('.series-line')!
    const top = (el: Element) => el.getBoundingClientRect().top - line.getBoundingClientRect().top
    await expect(top(await canvas.findByRole('button', { name: 'Link' }))).toBeLessThan(2)
    await expect(top(line.querySelector('.series-line-above')!)).toBeLessThan(top(line.querySelector('.series-title')!))
    // The chip is no part of the link's name.
    await expect(canvas.getByRole('link', { name: 'Iron Petal Academy' })).toBeVisible()
  },
}

/** A line that opens a window instead of the series page. */
export const OpensAWindow: Story = {
  args: { seriesId: null, title: 'Under the Willow Gate', onOpen: fn(), openLabel: 'Open Under the Willow Gate in Discover' },
  play: async ({ canvas, args, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Open Under the Willow Gate in Discover' }))
    await expect(args.onOpen).toHaveBeenCalledOnce()
  },
}

const everything = (title: string, facts: string[]) => (
  <>
    <SeriesLine size="sm" lead="1" seriesId={1} title={title} coverUrl={cover(1)} end="34" />
    <SeriesLine
      seriesId={2}
      title={title}
      coverUrl={cover(2)}
      meta={facts}
      keep="10 min"
      bar={<ProgressBar kind="read" value={3} max={9} />}
      end={
        <ActionIcon variant="subtle" color="var(--neutral)" aria-label="Close">
          <IconX size={16} />
        </ActionIcon>
      }
    />
    <SeriesLine
      size="lg"
      seriesId={3}
      title={title}
      coverUrl={cover(3)}
      meta={facts}
      pills={pill}
      end={<Button size="xs">OK</Button>}
    />
  </>
)

export const German: Story = {
  render: () => (
    <Rows width={360}>
      {everything('Die Wiedergeburt der Hochgeschwindigkeitszugbegleiterin', ['Warteschlangenposition 12', 'Benachrichtigungseinstellungen'])}
    </Rows>
  ),
}

export const RightToLeft: Story = {
  render: () => <Rows dir="rtl">{everything('فوانيس فوق كاسومي', ['الفصل 143', 'MangaDex'])}</Rows>,
  play: async ({ canvasElement }) => {
    const line = canvasElement.querySelector<HTMLElement>('.series-line[data-size="md"]')!
    const coverBox = line.querySelector('.thumb')!.getBoundingClientRect()
    await expect(coverBox.left).toBeGreaterThan(line.querySelector('.series-line-text')!.getBoundingClientRect().left)
  },
}

/** On a phone the facts may wrap, and the buttons of a large line go under it. */
export const Phone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  render: () => <Rows>{everything(LONG, ['Ch. 143', 'MangaDex', 'three weeks ago'])}</Rows>,
}
