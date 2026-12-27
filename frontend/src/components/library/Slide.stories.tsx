import { useRef, useState } from 'react'
import { Button, Group, SimpleGrid } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, spyOn, waitFor } from 'storybook/test'
import { librarySeries } from '../../../.storybook/mocks/library'
import { slideTo } from '../../lib/slideTo'
import { CoverCard } from '../ui/CoverCard'

const byAdded = librarySeries.slice(0, 12)
const byTitle = [...byAdded].sort((a, b) => a.displayTitle.localeCompare(b.displayTitle))

/** `slideTo` over the Library's covers. The figures of a move are in lib/slideTo.test.tsx. */
function Slide({ covers = byAdded.length }: { covers?: number }) {
  const list = useRef<HTMLDivElement>(null)
  const many = covers > byAdded.length
  const all = many
    ? Array.from({ length: covers }, (_, i) => ({ ...librarySeries[i % librarySeries.length], id: 1000 + i }))
    : byAdded
  const [shown, setShown] = useState(all)
  const press = (next: typeof all) => slideTo(list.current, () => setShown(next))
  return (
    <>
      <Group mb="md">
        <Button onClick={() => press(shown === all ? (many ? swapped(all) : byTitle) : all)}>Order</Button>
        <Button onClick={() => press(shown.length === all.length ? all.filter((_, i) => i % 3 !== 1) : all)}>Shelf</Button>
      </Group>
      <div ref={list}>
        <SimpleGrid cols={6} spacing="md">
          {shown.map((s) => (
            <CoverCard key={s.id} series={s} readTracking selectMode={false} selected={false} onToggle={() => {}} menu />
          ))}
        </SimpleGrid>
      </div>
    </>
  )
}

/** Every cover trades places with its neighbour, so all of them move. */
const swapped = <T,>(list: T[]) => list.map((_, i) => list[i % 2 === 0 ? Math.min(i + 1, list.length - 1) : i - 1])

const meta = {
  component: Slide,
  parameters: { layout: 'padded' },
  // The runner asks for reduced motion, and these are about the motion.
  beforeEach: () => {
    const real = window.matchMedia.bind(window)
    const spy = spyOn(window, 'matchMedia').mockImplementation((query) =>
      real(query.includes('prefers-reduced-motion') ? 'not all' : query),
    )
    return () => spy.mockRestore()
  },
} satisfies Meta<typeof Slide>

export default meta
type Story = StoryObj<typeof meta>

const card = (canvasElement: HTMLElement, id: number) => canvasElement.querySelector<HTMLElement>(`[data-reflow="series:${id}"]`)!
const moves = (el: HTMLElement) => el.getAnimations().filter((a) => a.constructor === Animation)

export const Order: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const first = byTitle.find((s, i) => byAdded[i].id !== s.id)!
    await userEvent.click(await canvas.findByRole('button', { name: 'Order' }))
    await expect(moves(card(canvasElement, first.id))).toHaveLength(1)
    await waitFor(() => expect(moves(card(canvasElement, first.id))).toHaveLength(0))
  },
}

export const Shelf: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Shelf' }))
    // What went can't be reached, and is gone a moment later.
    await waitFor(() => expect(canvasElement.querySelectorAll('.library-card[aria-hidden]')).toHaveLength(0))
    await expect(canvasElement.querySelectorAll('[data-reflow]')).toHaveLength(8)
    await userEvent.click(canvas.getByRole('button', { name: 'Shelf' }))
    await expect(canvasElement.querySelectorAll('[data-reflow]')).toHaveLength(12)
  },
}

export const TwoPressesQuickly: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const order = await canvas.findByRole('button', { name: 'Order' })
    const ids = () => [...canvasElement.querySelectorAll('[data-reflow]')].map((el) => el.getAttribute('data-reflow'))
    const before = ids()
    await userEvent.dblClick(order)
    await expect(ids()).toEqual(before)
    for (const id of byAdded.map((s) => s.id)) await expect(moves(card(canvasElement, id)).length).toBeLessThanOrEqual(1)
    await waitFor(() => expect(byAdded.flatMap((s) => moves(card(canvasElement, s.id)))).toHaveLength(0))
  },
}

export const ReducedMotion: Story = {
  beforeEach: () => {
    localStorage.setItem('maki-a11y', JSON.stringify({ reduceMotion: 'always' }))
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Set through the page's own store, which read its record before this story put one there.
    const { reloadA11yPrefs } = await import('../../lib/a11yPrefs')
    reloadA11yPrefs()
    await userEvent.click(await canvas.findByRole('button', { name: 'Order' }))
    await expect(byAdded.flatMap((s) => moves(card(canvasElement, s.id)))).toHaveLength(0)
    await expect(canvasElement.querySelector('[data-reflow]')).toHaveAttribute('data-reflow', `series:${byTitle[0].id}`)
    localStorage.removeItem('maki-a11y')
    reloadA11yPrefs()
  },
}

/** For measuring painted frames: two hundred covers, every one on screen moving. */
export const TwoHundredCovers: Story = { args: { covers: 200 } }
