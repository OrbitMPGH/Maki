import { useEffect, useRef, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { LongPage } from '../../../.storybook/LongPage'
import { onPhone } from '../../../.storybook/phone'
import { useBottomEdge } from '../../lib/pageEdges'
import { ALL_ITEMS } from '../../nav'
import { PhoneBar } from './PhoneBar'

const phone = onPhone()
const at = (address: string) => ({ router: { initialEntries: [address] } })

const meta = {
  component: PhoneBar,
  tags: ['ai-generated'],
  globals: phone.globals,
  parameters: { layout: 'fullscreen', ...phone.parameters, ...at('/library') },
  args: { items: ALL_ITEMS, badges: {}, searchOpen: false, onSearch: fn() },
  render: (args) => (
    <LongPage>
      <PhoneBar {...args} />
    </LongPage>
  ),
} satisfies Meta<typeof PhoneBar>

export default meta
type Story = StoryObj<typeof meta>

const barOf = (canvas: ReturnType<typeof within>) => canvas.findByRole('navigation', { name: 'Main' })
const placesOf = (bar: HTMLElement) => [...bar.children] as HTMLElement[]
const litIn = (bar: HTMLElement) => placesOf(bar).filter((el) => el.hasAttribute('data-lit')).map((el) => el.textContent)

/** At the window's lower edge, each place as wide as the next and large enough for a thumb. */
async function expectEvenPlaces(bar: HTMLElement, names: string[]) {
  const places = placesOf(bar)
  await expect(places.map((el) => el.textContent)).toEqual(names)
  await expect(Math.round(bar.getBoundingClientRect().bottom)).toBe(window.innerHeight)
  const boxes = places.map((el) => el.getBoundingClientRect())
  for (const box of boxes) {
    await expect(box.width).toBeCloseTo(boxes[0].width, 0)
    await expect(box.width).toBeGreaterThanOrEqual(48)
    await expect(box.height).toBeGreaterThanOrEqual(48)
  }
}

export const FivePlaces: Story = {
  play: async ({ canvas, args, userEvent }) => {
    const bar = await barOf(canvas)
    await expectEvenPlaces(bar, ['Home', 'Library', 'Discover', 'Search', 'Menu'])
    await expect(within(bar).getByRole('link', { name: 'Library' })).toHaveAttribute('aria-current', 'page')
    await expect(litIn(bar)).toEqual(['Library'])
    await userEvent.click(within(bar).getByRole('button', { name: 'Search' }))
    await expect(args.onSearch).toHaveBeenCalledOnce()
  },
}

export const HomeSwitchedOff: Story = {
  args: { items: ALL_ITEMS.filter((item) => item.path !== '/home') },
  play: async ({ canvas }) => {
    await expectEvenPlaces(await barOf(canvas), ['Library', 'Discover', 'Search', 'Menu'])
  },
}

export const NeitherHomeNorDiscover: Story = {
  args: { items: ALL_ITEMS.filter((item) => item.path !== '/home' && item.path !== '/discover') },
  play: async ({ canvas }) => {
    await expectEvenPlaces(await barOf(canvas), ['Library', 'Search', 'Menu'])
  },
}

/** A series belongs to Library, and Stats is a place in the Menu sheet. */
export const PlaceInsideTheMenu: Story = {
  parameters: at('/stats'),
  play: async ({ canvas }) => {
    const bar = await barOf(canvas)
    await expect(litIn(bar)).toEqual(['Menu'])
    await expect(bar.querySelector('[aria-current]')).toBeNull()
  },
}

export const SeriesLightsLibrary: Story = {
  parameters: at('/series/1'),
  play: async ({ canvas }) => {
    const bar = await barOf(canvas)
    await expect(litIn(bar)).toEqual(['Library'])
    await expect(within(bar).getByRole('link', { name: 'Library' })).toHaveAttribute('aria-current', 'true')
  },
}

export const SearchIsOpen: Story = {
  args: { searchOpen: true },
  play: async ({ canvas }) => {
    const bar = await barOf(canvas)
    await expect(litIn(bar)).toEqual(['Search'])
    await expect(within(bar).getByRole('button', { name: 'Search' })).toHaveAttribute('aria-expanded', 'true')
  },
}

export const HealthProblems: Story = {
  args: { badges: { '/health': { count: 3, tone: 'danger' } } },
  play: async ({ canvas }) => {
    const menu = await canvas.findByRole('button', { name: 'Menu, 3 health problems' })
    await expect(menu.querySelector('.burger-dot')).toBeVisible()
  },
}

/** Pressing the open place goes to the top, and keeps what the address holds. */
export const SecondPressGoesToTheTop: Story = {
  parameters: at('/library?status=ongoing'),
  play: async ({ canvas, userEvent }) => {
    const bar = await barOf(canvas)
    window.scrollTo(0, 1200)
    await waitFor(() => expect(window.scrollY).toBe(1200))
    await userEvent.click(within(bar).getByRole('link', { name: 'Library' }))
    await waitFor(() => expect(window.scrollY).toBe(0))
    await expect(canvas.getByLabelText('Address')).toHaveTextContent('/library?status=ongoing')
    await userEvent.click(within(bar).getByRole('link', { name: 'Discover' }))
    await waitFor(() => expect(canvas.getByLabelText('Address')).toHaveTextContent('/discover'))
  },
}

const START = 'story-start-selecting'

/** What a list's selection bar does to the edge, without the list. */
function Selection({ onDone }: { onDone: () => void }) {
  const ref = useRef<HTMLDivElement>(null)
  useBottomEdge('selection-bar', ref)
  return (
    <div
      ref={ref}
      className="selection-bar"
      style={{ position: 'fixed', insetInline: 0, bottom: 0, height: 56, background: 'var(--surface-raised)' }}
    >
      <button type="button" onClick={onDone}>
        Done
      </button>
    </div>
  )
}

function Selectable({ children }: { children: React.ReactNode }) {
  const [selecting, setSelecting] = useState(false)
  useEffect(() => {
    const start = () => setSelecting(true)
    window.addEventListener(START, start)
    return () => window.removeEventListener(START, start)
  }, [])
  return (
    <LongPage>
      {children}
      {selecting && <Selection onDone={() => setSelecting(false)} />}
    </LongPage>
  )
}

/** The selection bar takes its place, and the focus with it. */
export const Selecting: Story = {
  render: (args) => (
    <Selectable>
      <PhoneBar {...args} />
    </Selectable>
  ),
  play: async ({ canvas, userEvent }) => {
    const bar = await barOf(canvas)
    within(bar).getByRole('link', { name: 'Library' }).focus()
    window.dispatchEvent(new Event(START))
    const done = await canvas.findByRole('button', { name: 'Done' })
    await waitFor(() => expect(bar).toHaveAttribute('inert'))
    await expect(done).toHaveFocus()
    await userEvent.click(done)
    await waitFor(() => expect(bar).not.toHaveAttribute('inert'))
    await expect(bar).toBeVisible()
  },
}

const small = onPhone('smallPhone')

/** The longest labels on the narrowest phone: one line each, and none cut. */
export const GermanOnASmallPhone: Story = {
  globals: { ...small.globals, locale: 'de' },
  parameters: small.parameters,
  play: async ({ canvas }) => {
    const bar = await canvas.findByRole('navigation')
    for (const place of placesOf(bar)) {
      const label = place.querySelector<HTMLElement>('.phone-bar-label')!
      await expect(label.getBoundingClientRect().height).toBeLessThan(20)
      await expect(label.scrollWidth).toBeLessThanOrEqual(label.clientWidth)
      await expect(place.getBoundingClientRect().width).toBeGreaterThanOrEqual(48)
    }
  },
}

export const RightToLeft: Story = {
  play: async ({ canvas }) => {
    const places = placesOf(await barOf(canvas))
    // The next story's provider puts it back.
    document.documentElement.dir = 'rtl'
    await expect(places[0].getBoundingClientRect().left).toBeGreaterThan(places[4].getBoundingClientRect().left)
  },
}
