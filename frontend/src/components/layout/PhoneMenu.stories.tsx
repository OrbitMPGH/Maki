import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { adminMe, api, signedInAs } from '../../../.storybook/mocks/api'
import { updateAvailable } from '../../../.storybook/mocks/shell'
import { LongPage } from '../../../.storybook/LongPage'
import { onPhone } from '../../../.storybook/phone'
import { ALL_ITEMS, navSections, type NavAvailability } from '../../nav'
import { PhoneBar } from './PhoneBar'

const phone = onPhone()
const everything: NavAvailability = {
  isAdmin: true,
  discoverAvailable: true,
  homeEnabled: true,
  canAdd: true,
  canImport: true,
  canTrack: true,
  requestsVisible: true,
}
const itemsFor = (more: Partial<NavAvailability>) => navSections({ ...everything, ...more }).flatMap((s) => s.items)

/** The Menu sheet as it is used: from the bar, and standing on it. */
const meta = {
  component: PhoneBar,
  tags: ['ai-generated'],
  globals: phone.globals,
  parameters: { layout: 'fullscreen', ...phone.parameters, router: { initialEntries: ['/library'] } },
  args: {
    items: ALL_ITEMS,
    badges: { '/requests': { count: 2 }, '/health': { count: 3, tone: 'warn' } },
    searchOpen: false,
    onSearch: fn(),
  },
  render: (args) => (
    <LongPage>
      <PhoneBar {...args} />
    </LongPage>
  ),
} satisfies Meta<typeof PhoneBar>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = ReturnType<typeof within>
type User = { click: (el: Element) => Promise<void> }

const bodyOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)
const menuButton = (canvas: Canvas) => canvas.findByRole('button', { name: /^Menu/ })

async function openMenu(canvas: Canvas, canvasElement: HTMLElement, userEvent: User) {
  await userEvent.click(await menuButton(canvas))
  const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: 'Menu' })
  await waitFor(() => expect(dialog).toBeVisible())
  return dialog
}
const placesIn = (dialog: HTMLElement) =>
  [...dialog.querySelectorAll('.phone-menu-place-label')].map((el) => el.textContent)
const expectClosed = (canvasElement: HTMLElement) =>
  waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'Menu' })).toBeNull())

export const Admin: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openMenu(canvas, canvasElement, userEvent)
    const sheet = within(dialog)
    await expect(placesIn(dialog)).toEqual([
      'Add series',
      'Import',
      'Stats',
      'Activity',
      'Requests',
      'Scrobble',
      'Health',
      'Settings',
    ])
    await expect(sheet.getByRole('link', { name: 'Requests 2' })).toBeVisible()
    await expect(sheet.getByRole('link', { name: 'Health 3' })).toBeVisible()
    await expect(await sheet.findByRole('link', { name: 'Activity 2 left' })).toBeVisible()
    await expect(await sheet.findByText('Maki')).toBeVisible()
    await expect(await sheet.findByText('Level 12')).toBeVisible()
    await expect(sheet.getByText('Administrator')).toBeVisible()
    await expect(sheet.getByRole('link', { name: 'Account' })).toHaveAttribute('href', '/settings?tab=account')
    await expect(sheet.getByRole('link', { name: 'Star on GitHub' })).toBeVisible()
    await expect(sheet.getByRole('button', { name: 'Help & feedback' })).toBeVisible()
    await expect(sheet.getByRole('button', { name: 'Sign out' })).toBeVisible()
    await expect(await sheet.findByText('v0.32.0')).toBeVisible()
    // The bar stays in sight and usable under it.
    const bar = canvasElement.querySelector('.phone-bar')!
    await waitFor(() =>
      expect(dialog.getBoundingClientRect().bottom).toBeLessThanOrEqual(bar.getBoundingClientRect().top + 1),
    )
  },
}

export const Member: Story = {
  args: { items: itemsFor({ isAdmin: false, canAdd: false, canImport: false }), badges: {} },
  parameters: { auth: 'reader', msw: [http.get(api('/system/update'), () => HttpResponse.json(updateAvailable))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openMenu(canvas, canvasElement, userEvent)
    const sheet = within(dialog)
    await expect(placesIn(dialog)).not.toContain('Import')
    await expect(placesIn(dialog)).toContain('Requests')
    await expect(await sheet.findByText('Rin')).toBeVisible()
    await expect(sheet.queryByText('Administrator')).toBeNull()
    // Only an admin can act on a new version.
    await expect(await sheet.findByText('Star on GitHub')).toBeVisible()
    await expect(sheet.queryByText(/^Update/)).toBeNull()
  },
}

export const SingleUser: Story = {
  args: { items: itemsFor({ requestsVisible: false }) },
  parameters: { msw: [signedInAs({ ...adminMe, singleUser: true })] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openMenu(canvas, canvasElement, userEvent)
    await expect(placesIn(dialog)).not.toContain('Requests')
    await expect(await within(dialog).findByRole('link', { name: 'Account' })).toBeVisible()
  },
}

export const NewVersion: Story = {
  parameters: { msw: [http.get(api('/system/update'), () => HttpResponse.json(updateAvailable))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const sheet = within(await openMenu(canvas, canvasElement, userEvent))
    await expect(await sheet.findByText('Update 0.33.0 available')).toBeVisible()
    await userEvent.click(sheet.getByRole('button', { name: 'Skip 0.33.0' }))
    await expect(await sheet.findByText('Star on GitHub')).toBeVisible()
    // The version brings it back.
    await userEvent.click(await sheet.findByRole('button', { name: 'v0.32.0' }))
    await expect(await sheet.findByText('Update 0.33.0 available')).toBeVisible()
  },
}

export const HelpOpensOverIt: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const sheet = within(await openMenu(canvas, canvasElement, userEvent))
    await userEvent.click(sheet.getByRole('button', { name: 'Help & feedback' }))
    const bug = await bodyOf(canvasElement).findByRole('menuitem', { name: 'Report a bug' })
    await waitFor(() => expect(bug).toBeVisible())
    const box = bug.getBoundingClientRect()
    await expect(bug.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2))).toBe(true)
  },
}

export const FollowingAPlaceClosesIt: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const sheet = within(await openMenu(canvas, canvasElement, userEvent))
    await userEvent.click(sheet.getByRole('link', { name: 'Stats' }))
    await expectClosed(canvasElement)
    await expect(canvas.getByLabelText('Address')).toHaveTextContent('/stats')
    await expect(await menuButton(canvas)).toHaveAttribute('data-lit')
  },
}

/** Menu again closes it and keeps the focus, and another place in the bar goes there. */
export const TheBarStaysUsable: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, canvasElement, userEvent)
    const menu = canvasElement.querySelector<HTMLElement>('.phone-bar-item:last-child')!
    await expect(menu).toHaveAttribute('aria-expanded', 'true')
    await userEvent.click(menu)
    await expectClosed(canvasElement)
    await waitFor(() => expect(menu).toHaveFocus())

    await openMenu(canvas, canvasElement, userEvent)
    await userEvent.click(canvasElement.querySelector('.phone-bar-item[href="/discover"]')!)
    await expectClosed(canvasElement)
    await expect(canvas.getByLabelText('Address')).toHaveTextContent('/discover')
  },
}

export const EscapeGivesTheFocusBack: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, canvasElement, userEvent)
    await userEvent.keyboard('{Escape}')
    await expectClosed(canvasElement)
    await waitFor(async () => expect(await menuButton(canvas)).toHaveFocus())
  },
}

export const BackClosesItAndStays: Story = {
  // An entry of its own, so a sheet without one closes nothing instead of leaving the story.
  beforeEach: () => window.history.pushState(window.history.state, ''),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, canvasElement, userEvent)
    // Its entry comes a moment after it opens.
    await new Promise((resolve) => setTimeout(resolve, 50))
    window.history.back()
    await expectClosed(canvasElement)
    await expect(canvas.getByLabelText('Address')).toHaveTextContent('/library')
  },
}

const small = onPhone('smallPhone')

/** Everything in it by keyboard on the smallest phone, scrolled into sight and above the bar. */
export const EverythingByKeyboard: Story = {
  globals: small.globals,
  parameters: { ...small.parameters, msw: [http.get(api('/system/update'), () => HttpResponse.json(updateAvailable))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openMenu(canvas, canvasElement, userEvent)
    await within(dialog).findByText('Update 0.33.0 available')
    await within(dialog).findByText('v0.32.0')
    const all = [...dialog.querySelectorAll<HTMLElement>('a[href], button')].filter((el) => el.checkVisibility())
    const missing = new Set(all)
    const barTop = canvasElement.querySelector('.phone-bar')!.getBoundingClientRect().top
    for (let i = 0; i < all.length + 3 && missing.size > 0; i++) {
      await userEvent.tab()
      const el = document.activeElement as HTMLElement
      if (!missing.delete(el)) continue
      await waitFor(() => expect(el.getBoundingClientRect().bottom).toBeLessThanOrEqual(barTop + 1))
      await expect(el.getBoundingClientRect().top).toBeGreaterThanOrEqual(0)
    }
    await expect([...missing].map((el) => el.textContent)).toEqual([])
  },
}
