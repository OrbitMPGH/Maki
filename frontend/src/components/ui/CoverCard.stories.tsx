import { getJson, spyJson } from '@sb/mocks/api'
import { librarySeries } from '@sb/mocks/home'
import { bodyOf, calledTimes, calledWith, clickBtn, clickRole, expect, fn, goneRole, noRole, noText, seeRole, seeRoles, seeText, textPlay, wf, withWidth, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { setCardProgress } from '@/lib/cardProgress'
import { CoverCard } from './CoverCard'

const [lanterns, kitchen, ironPetal, , shiokaze, ashen, , bluefin, graveRobber, , neon] = librarySeries
const readingProgress = () => { setCardProgress('reading'); return () => setCardProgress('downloads') }
const imgOf = (c: Scope, name: string | RegExp) => c.findByRole('img', { name })
const notificationsSet = fn()
const meta = {
  component: CoverCard, tags: ['ai-generated'], parameters: { layout: 'centered' }, decorators: [withWidth(200)],
  args: { series: lanterns, selectMode: false, selected: false, readTracking: true, onToggle: fn() },
} satisfies Meta<typeof CoverCard>

export default meta
type Story = StoryObj<typeof meta>
const card = (series: typeof lanterns, play?: Story['play'], extra?: Partial<Story['args']>): Story => ({ args: { series, ...extra }, ...(play && { play }) })
const readingBar = (series: typeof lanterns, play: Story['play']): Story => ({ args: { series }, beforeEach: readingProgress, play })
export const PartlyRead: Story = {
  play: async ({ canvas }) => {
    await wf(() => expect(canvas.getByRole('link')).toHaveAttribute('href', '/series/1'))
    await expect(await seeText(canvas, '3 new')).toHaveAttribute('data-tip', '3 new chapters to read')
  },
}
export const UnreadButNothingNew = card({ ...lanterns, newChapterCount: 0 }, async ({ canvas }) => {
  await noText(canvas, /new$/); await seeText(canvas, /^\d+ of \d+$/)
  await expect(await imgOf(canvas, /downloaded read$/)).toHaveAttribute('data-read', 'part')
})
export const FullyRead = card(shiokaze, async ({ canvas }) => {
  await noText(canvas, /new$/)
  const disc = await imgOf(canvas, /\. All downloaded chapters read$/)
  await wf(() => expect(disc).toHaveAttribute('data-read', 'all'))
  await expect(disc.style.getPropertyValue('--ring-pct')).toBe('100%')
})
export const ReadingBar = readingBar(
  { ...lanterns, status: 'Hiatus', monitored: true, readingStatus: 'OnHold', progressTotal: 48, progressHave: 24, progressRead: 24 },
  async ({ canvas }) => {
    const disc = await imgOf(canvas, /^Hiatus$/)
    await expect(disc).toHaveAttribute('data-tip', 'Hiatus'); await expect(disc).not.toHaveAttribute('data-read')
    const bar = (await canvas.findByRole('link')).querySelector('.cover-bar-hit')
    const [dl, rd] = [bar?.querySelector<HTMLElement>('.cover-bar-fill'), bar?.querySelector<HTMLElement>('.cover-bar-read')]
    await expect(bar).toHaveAttribute('data-tip', '24 of 48 downloaded, 24 read')
    await expect(dl?.style.width).toBe('50%'); await expect(rd?.style.width).toBe('50%')
    await expect(dl?.getBoundingClientRect().top).toBe(rd!.getBoundingClientRect().top)
    await expect(dl?.getBoundingClientRect().bottom).toBe(rd!.getBoundingClientRect().bottom)
  },
)
export const ReadingBarLeavesOutSwitchedOff = readingBar(
  { ...lanterns, progressTotal: 140, progressHave: 140, progressReadable: 120, progressRead: 120 },
  async ({ canvas }) => {
    const el = await canvas.findByRole('link')
    await wf(() => {
      const bar = el.querySelector('.cover-bar')
      expect(bar).toHaveAttribute('data-finished')
      expect(bar?.querySelector<HTMLElement>('.cover-bar-read')?.style.width).toBe('100%')
    })
  },
)
export const Completed = card(kitchen)
export const DownloadingAndBehind = card(ironPetal, async ({ canvas }) => {
  await expect(await canvas.findByText((_, el) => el?.tagName === 'SPAN' && /^60( of |\/)88$/.test(el.textContent ?? ''))).toBeVisible()
  await expect(await imgOf(canvas, /downloaded read$/)).toHaveAttribute('data-read', 'part')
})
export const NotMonitored = card(neon, async ({ canvas }) => {
  await expect(await imgOf(canvas, 'Not monitored')).toBeInTheDocument()
  await expect(await imgOf(canvas, /, not monitored(\.|$)/)).toHaveAttribute('data-unmonitored')
})
export const Muted = card({ ...ashen, notificationMode: 'Muted' }, async ({ canvas }) => { await expect(await imgOf(canvas, 'Notifications muted')).toBeInTheDocument() })
export const ReadTrackingOff = card(lanterns, async ({ canvas }) => { await seeText(canvas, '3 new'); await noRole(canvas, 'img', /downloaded read$/) }, { readTracking: false })
export const NeverTracked = card(bluefin)
export const NoCover = card({ ...graveRobber, coverUrl: null })
export const LongTitle = card({ ...graveRobber, displayTitle: 'Grave Robber of the Seventh Hall: The Complete Chronicle of Everything Below the Capital' })
export const NoChaptersListed = card({ ...graveRobber, totalChapters: null, wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null }, textPlay('No chapters'))
export const SelectMode: Story = {
  args: { selectMode: true },
  play: async ({ args, canvas, userEvent }) => {
    const box = await canvas.findByRole('checkbox')
    await expect(box).toHaveAttribute('aria-checked', 'false')
    await userEvent.click(box); await calledWith(args.onToggle, 1, false);(args.onToggle as ReturnType<typeof fn>).mockClear()
    box.focus(); await userEvent.keyboard(' ')
    await calledTimes(args.onToggle, 1); await expect(args.onToggle).toHaveBeenCalledWith(1)
  },
}
export const Selected: Story = { args: { selectMode: true, selected: true } }
export const SavedOffline: Story = { args: { offline: 'saved' }, play: async ({ canvas }) => { await expect(await imgOf(canvas, 'Saved on this device')).toBeInTheDocument() } }
export const UnavailableOffline: Story = {
  args: { offline: 'unavailable' },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Not available offline'); await noText(canvas, '3 new')
    await wf(() => expect(canvas.getByRole('link')).toHaveAttribute('data-offline', 'unavailable'))
  },
}
export const WithMenu: Story = {
  args: { menu: true },
  parameters: {
    msw: [
      getJson('/reader/series/:id/continue', { chapterId: 1012, page: 3 }),
      spyJson<{ mode: string }>('post', '/series/:id/notifications', (b) => notificationsSet(b.mode), { notificationMode: 'Muted' }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    const trigger = await canvas.findByRole('button', { name: 'More options for Lanterns Over Kasumi' })
    await expect(canvas.getByRole('link')).not.toContainElement(trigger); await noRole(body, 'menu')
    await userEvent.click(trigger)
    await seeRoles(body, 'menuitem', 'Open series', 'Continue reading', 'Stop monitoring')
    await clickRole(body, userEvent, 'menuitem', 'Mute notifications')
    await calledWith(notificationsSet, 'Muted')
    await goneRole(body, 'menu')
  },
}
export const WithMenuNotMonitored = card({ ...neon, notificationMode: 'Muted' }, async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, /^More options for /)
  await seeRoles(bodyOf(canvasElement), 'menuitem', 'Monitor for new chapters', 'Unmute notifications')
}, { menu: true })
export const WithMenuInSelectMode: Story = {
  args: { menu: true, selectMode: true }, play: async ({ canvas }) => { await seeRole(canvas, 'checkbox'); await noRole(canvas, 'button', /^More options for /) },
}
