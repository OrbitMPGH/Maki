import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, within } from 'storybook/test'
import { Button } from '@mantine/core'
import {
  IconBell,
  IconChecks,
  IconListCheck,
  IconPlayerPlay,
  IconPlus,
  IconRefresh,
  IconRoute,
  IconScan,
  IconSettings,
  IconTrash,
} from '../../lib/icons'
import { PageHeader, type HeaderAction } from './PageHeader'
import { Menu } from './Menu'

const meta = {
  component: PageHeader,
  tags: ['ai-generated'],
  args: { title: 'Library' },
} satisfies Meta<typeof PageHeader>

export default meta
type Story = StoryObj<typeof meta>

const phone = { viewport: { value: 'mobile2', isRotated: false } }

export const Default: Story = {
  args: {
    description: 'Every series Maki tracks, with what is new since you last read.',
    actions: <Button leftSection={<IconPlus size={16} />}>Add series</Button>,
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: 'Library' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /add series/i })).toBeVisible()
  },
}

export const Compact: Story = {
  args: { title: 'Activity', compact: true },
}

const press = fn()

/** What each page offers, as it says it itself. */
const PAGES: { title: string; items: HeaderAction[] }[] = [
  {
    title: 'Library',
    items: [
      { id: 'select', label: 'Select', icon: IconListCheck, phone: 'icon', onClick: press },
      { id: 'add', label: 'Add series', icon: IconPlus, to: '/add', primary: true, phone: 'button' },
    ],
  },
  {
    title: 'Health',
    items: [
      { id: 'check', label: 'Check now', icon: IconRefresh, phone: 'icon', onClick: press },
      { id: 'settings', label: 'Health settings', icon: IconSettings, to: '/settings', wide: 'icon' },
      {
        id: 'scan',
        label: 'Scan files',
        icon: IconScan,
        primary: true,
        variant: 'default',
        phone: 'button',
        menu: <Menu.Item>Index</Menu.Item>,
      },
    ],
  },
  {
    title: 'Notifications',
    items: [
      { id: 'settings', label: 'Notification settings', icon: IconSettings, to: '/settings', wide: 'icon' },
      { id: 'read', label: 'Mark all read', icon: IconChecks, phone: 'icon', onClick: press },
      { id: 'clear', label: 'Clear all', icon: IconTrash, danger: true, onClick: press },
    ],
  },
  {
    title: 'Scrobble',
    items: [
      { id: 'trackers', label: 'Set up trackers', icon: IconSettings, to: '/settings' },
      { id: 'sync', label: 'Sync now', icon: IconRefresh, primary: true, phone: 'button', onClick: press },
    ],
  },
  { title: 'Settings', items: [{ id: 'setup', label: 'Setup guide', icon: IconRoute, variant: 'light', onClick: press }] },
  {
    title: 'Stats',
    items: [{ id: 'rewind', label: 'Play Rewind', icon: IconPlayerPlay, primary: true, phone: 'icon', onClick: press }],
  },
  {
    title: 'Grave Robber of the Seventh Hall Committee',
    items: [{ id: 'follow', label: 'Follow', icon: IconBell, phone: 'button', onClick: press }],
  },
]

const Pages = () => (
  <>
    {PAGES.map((page) => (
      <PageHeader key={page.title} title={page.title} items={page.items} />
    ))}
  </>
)

export const EveryPage: Story = {
  render: Pages,
  play: async ({ canvas }) => {
    for (const { items } of PAGES) {
      for (const { label, to } of items) await expect(canvas.getAllByRole(to ? 'link' : 'button', { name: label })[0]).toBeVisible()
    }
    await expect(canvas.queryByRole('button', { name: 'More actions' })).toBeNull()
  },
}

/** On a phone everything a wide window offers is still there, in the row or behind "...". */
export const EveryPageOnAPhone: Story = {
  render: Pages,
  globals: phone,
  play: async ({ canvasElement, userEvent }) => {
    const headers = [...canvasElement.querySelectorAll<HTMLElement>('.page-header')]
    for (const [i, { items }] of PAGES.entries()) {
      const row = within(headers[i])
      const actions = headers[i].querySelector<HTMLElement>('.page-header-actions')!
      await expect(actions.getBoundingClientRect().height).toBeLessThanOrEqual(44)
      await expect(actions.getBoundingClientRect().top).toBe(row.getByRole('heading').getBoundingClientRect().top)
      const behind = items.filter((a) => a.phone === undefined || a.phone === 'more')
      for (const { label, to } of items.filter((a) => !behind.includes(a)))
        await expect(row.getByRole(to ? 'link' : 'button', { name: label })).toBeVisible()
      if (behind.length === 0) {
        await expect(row.queryByRole('button', { name: 'More actions' })).toBeNull()
        continue
      }
      await userEvent.click(row.getByRole('button', { name: 'More actions' }))
      const body = within(canvasElement.ownerDocument.body)
      for (const { label } of behind) await expect(await body.findByRole('menuitem', { name: label })).toBeVisible()
      await userEvent.keyboard('{Escape}')
    }
  },
}

/** Where the title's longest word doesn't fit beside them, the actions stand in a row of their own. */
export const LongWordsOnAPhone: Story = {
  args: {
    title: 'Benachrichtigungseinstellungen',
    items: [
      { id: 'check', label: 'Jetzt prüfen', icon: IconRefresh, phone: 'icon', onClick: press },
      { id: 'scan', label: 'Dateien scannen', icon: IconScan, primary: true, phone: 'button', onClick: press },
    ],
  },
  globals: phone,
  play: async ({ canvas, canvasElement }) => {
    const header = canvasElement.querySelector<HTMLElement>('.page-header')!
    const main = canvas.getByRole('button', { name: 'Dateien scannen' })
    await expect(within(main).getByText('Dateien scannen')).toBeVisible()
    await expect(main.getBoundingClientRect().top).toBeGreaterThanOrEqual(canvas.getByRole('heading').getBoundingClientRect().bottom)
    await expect(main.getBoundingClientRect().right).toBeLessThanOrEqual(header.getBoundingClientRect().right + 0.5)
    await expect(main.getBoundingClientRect().top).toBe(canvas.getByRole('button', { name: 'Jetzt prüfen' }).getBoundingClientRect().top)
  },
}

/** An action that can't be used stays reachable, so its reason can be read. */
export const WithAReason: Story = {
  args: {
    title: 'Scrobble',
    items: [
      { id: 'sync', label: 'Sync now', icon: IconRefresh, primary: true, phone: 'button', reason: 'No tracker is connected', onClick: press },
    ],
  },
  play: async ({ canvas, userEvent }) => {
    press.mockClear()
    const button = canvas.getByRole('button', { name: 'Sync now' })
    await expect(button).toHaveAttribute('aria-disabled', 'true')
    await userEvent.click(button)
    await expect(press).not.toHaveBeenCalled()
  },
}
