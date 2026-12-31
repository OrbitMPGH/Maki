import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import type { HomeReadingItem } from '../../api/hooks'
import { api } from '../../../.storybook/mocks/api'
import { continueReading } from '../../../.storybook/mocks/home'
import { LongPage } from '../../../.storybook/LongPage'
import { onPhone, scrollByHand } from '../../../.storybook/phone'
import { getConnectivity, onConnectivityChange, setConnectivity } from '../../lib/connectivity'
import { ALL_ITEMS } from '../../nav'
import { LastChapterStrip } from './LastChapterStrip'
import { PhoneBar } from './PhoneBar'

const phone = onPhone()
const at = (address: string) => ({ router: { initialEntries: [address] } })
const lastRead = (item: Partial<HomeReadingItem>) => ({
  msw: [
    http.get(api('/home/reading'), () =>
      HttpResponse.json({ continueReading: [{ ...continueReading[0], chapterLabel: 'Ch.132', ...item }] }),
    ),
  ],
})

const meta = {
  component: LastChapterStrip,
  tags: ['ai-generated'],
  globals: phone.globals,
  parameters: { layout: 'fullscreen', ...phone.parameters, ...at('/library'), ...lastRead({}) },
  render: () => (
    <LongPage>
      <LastChapterStrip />
      <PhoneBar items={ALL_ITEMS} badges={{}} searchOpen={false} onSearch={() => {}} />
    </LongPage>
  ),
} satisfies Meta<typeof LastChapterStrip>

export default meta
type Story = StoryObj<typeof meta>

const title = continueReading[0].seriesTitle
const dock = (root: HTMLElement) => root.querySelector<HTMLElement>('.last-chapter-dock')
/** The answer has arrived and the strip still isn't there. */
const expectNone = async (root: HTMLElement) => {
  await new Promise((resolve) => setTimeout(resolve, 300))
  await expect(dock(root)).toBeNull()
  await expect(root.querySelector('#main')).not.toHaveAttribute('data-last-chapter')
}

export const WithPage: Story = {
  play: async ({ canvas, canvasElement }) => {
    const link = await canvas.findByRole('link', { name: `Continue ${title}, chapter 132, page 12 of 24` })
    await expect(link).toHaveAttribute('href', `/read/${continueReading[0].chapterId}`)
    await expect(canvas.getByText('Ch. 132 · page 12 of 24')).toBeVisible()
    const bar = canvasElement.querySelector('.phone-bar')!.getBoundingClientRect()
    await expect(link.getBoundingClientRect().bottom).toBeLessThan(bar.top)
    await expect(link.getBoundingClientRect().height).toBeCloseTo(60, 0)
    await expect(canvasElement.querySelector('#main')).toHaveAttribute('data-last-chapter')
  },
}

/** Read in Kavita, which tells no page count. */
export const WithoutPages: Story = {
  parameters: lastRead({ page: 0, pageCount: 0 }),
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('link', { name: `Continue ${title}, chapter 132` })).toBeVisible()
    await expect(canvas.getByText('Ch. 132')).toBeVisible()
    await expect(canvasElement.querySelector('.last-chapter .progress-bar')).toBeNull()
  },
}

export const NextChapterNotStarted: Story = {
  parameters: lastRead({ chapterLabel: 'Vol.12 Ch.133', page: 0, pageCount: 21 }),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: `Continue ${title}, chapter 133` })).toBeVisible()
  },
}

export const LongTitle: Story = {
  parameters: lastRead({
    seriesTitle: 'The Lantern Keeper of the Ninth Harbour and the Winter That Would Not Leave Her Doorstep',
  }),
  play: async ({ canvas, canvasElement }) => {
    const link = await canvas.findByRole('link', { name: /^Continue The Lantern Keeper/ })
    await expect(link.getBoundingClientRect().height).toBeCloseTo(60, 0)
    await expect(link.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth - 8)
    await expect(canvasElement.querySelector('.last-chapter-open')).toBeVisible()
  },
}

/** Home shows the covers of Continue reading as they are, whatever the rating, and so does the strip. */
export const Mature: Story = {
  parameters: lastRead({ contentRating: 'pornographic' }),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /^Continue / })).toBeVisible()
  },
}

export const FoldsOnTheWayDown: Story = {
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('link', { name: /^Continue / })
    const main = canvasElement.querySelector<HTMLElement>('#main')!
    const height = main.offsetHeight
    await scrollByHand(600)
    await waitFor(() => expect(dock(canvasElement)).toHaveAttribute('inert'))
    await expect(main.offsetHeight).toBe(height)
    await scrollByHand(560)
    await waitFor(() => expect(dock(canvasElement)).not.toHaveAttribute('inert'))
  },
}

export const NotOnHome: Story = {
  parameters: at('/home'),
  play: async ({ canvasElement }) => expectNone(canvasElement),
}

export const NotInSettings: Story = {
  parameters: at('/settings?tab=library'),
  play: async ({ canvasElement }) => expectNone(canvasElement),
}

export const InDiscover: Story = {
  parameters: at('/discover/recommended'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /^Continue / })).toBeVisible()
  },
}

/** Any series, the one of the chapter or another. */
export const NotOnASeries: Story = {
  parameters: at('/series/999'),
  play: async ({ canvasElement }) => expectNone(canvasElement),
}

export const NotInActivity: Story = {
  parameters: at('/activity'),
  play: async ({ canvasElement }) => expectNone(canvasElement),
}

export const NothingRead: Story = {
  parameters: { msw: [http.get(api('/home/reading'), () => HttpResponse.json({ continueReading: [] }))] },
  play: async ({ canvasElement }) => expectNone(canvasElement),
}

const onItsSide = onPhone('phoneOnItsSide')

export const NotOnALowWindow: Story = {
  globals: onItsSide.globals,
  parameters: onItsSide.parameters,
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('navigation', { name: 'Main' })).toBeVisible()
    await expectNone(canvasElement)
  },
}

/** The chapter isn't on this device, so there is nothing to open. */
export const OfflineAndNotSaved: Story = {
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(dock(canvasElement)).not.toBeNull())
    // Every answer flips the connection back to online, so the story holds it.
    const hold = () => {
      if (getConnectivity() === 'online') setConnectivity('offline')
    }
    const stop = onConnectivityChange(hold)
    hold()
    try {
      await waitFor(() => expect(dock(canvasElement)).toBeNull())
    } finally {
      stop()
      setConnectivity('online')
    }
  },
}

export const RightToLeft: Story = {
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('link', { name: /^Continue / })
    // The next story's provider puts it back.
    document.documentElement.dir = 'rtl'
    const cover = canvasElement.querySelector('.last-chapter > :first-child')!.getBoundingClientRect()
    const open = canvasElement.querySelector('.last-chapter-open')!.getBoundingClientRect()
    await expect(cover.left).toBeGreaterThan(open.left)
  },
}
