import type { Meta, StoryObj } from '@storybook/react-vite'
import { DirectionProvider } from '@mantine/core'
import { expect } from 'storybook/test'
import { onPhone } from '../../../.storybook/phone'
import { i18n } from '../../i18n'
import { IconConfetti } from '../../lib/icons'
import { SETTINGS_ENTRIES, SETTINGS_TABS, entryVisible, tabParts } from '../../pages/settings/registry'
import { SettingsPhoneList, type PhoneListTab } from './SettingsPhoneList'

const tabs = (isAdmin: boolean): PhoneListTab[] => {
  const visible = SETTINGS_ENTRIES.filter((e) => entryVisible(e, isAdmin, () => isAdmin))
  return SETTINGS_TABS.filter((tab) => visible.some((e) => e.tab === tab.key)).map((tab) => {
    const { sections, cards } = tabParts(visible, tab.key)
    const about = (sections.length > 0 ? sections : cards).slice(0, 3).map((x) => i18n._(x.title))
    return { key: tab.key, label: i18n._(tab.label), icon: tab.icon, about: about.join(', ') }
  })
}
const New: PhoneListTab = { key: 'new', label: 'New', icon: IconConfetti, about: 'Drop folder, Reading status, Tap zones', count: 3 }

/** The names are only known once a language is, so they are looked up here. */
function List({ isAdmin = true, isNew = false }: { isAdmin?: boolean; isNew?: boolean }) {
  const all = tabs(isAdmin)
  return <SettingsPhoneList groups={[isNew ? [New] : [], all.slice(0, 3), all.slice(3)]} onOpen={() => {}} />
}

const meta = { ...onPhone(), component: List } satisfies Meta<typeof List>

export default meta
type Story = StoryObj<typeof meta>

export const Admin: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findAllByRole('link')).toHaveLength(8)
    await expect(canvas.getByRole('link', { name: /^Library/ })).toHaveAttribute('href', '/settings?tab=library')
  },
}

export const Member: Story = {
  args: { isAdmin: false },
  play: async ({ canvas }) => {
    await expect(await canvas.findAllByRole('link')).toHaveLength(3)
    await expect(canvas.queryByRole('link', { name: /^Downloads/ })).toBeNull()
  },
}

export const NewWithThree: Story = {
  args: { isNew: true },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByRole('link'))[0]).toHaveAccessibleName(/^New.*3$/)
  },
}

export const RightToLeft: Story = {
  args: { isNew: true },
  render: (args) => (
    <DirectionProvider initialDirection="rtl" detectDirection={false}>
      <div dir="rtl">
        <List {...args} />
      </div>
    </DirectionProvider>
  ),
}
