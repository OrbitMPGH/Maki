import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { bodyOf, clickBtn, noRole, phoneViewport, seeRole, seeRoles } from '../../../.storybook/storyHelpers'
import { SETTINGS_ENTRIES } from '../../pages/settings/registry'
import { SettingsIndex, SettingsJump } from './SettingsIndex'

const entries = SETTINGS_ENTRIES.filter((e) => e.tab === 'library')

const Cards = () => (
  <div style={{ display: 'flex', flexDirection: 'column', gap: 24, minHeight: 600 }}>
    {entries.map((e) => (
      <div key={e.id} id={`setting-${e.id}`} style={{ padding: 24, border: '1px solid var(--line, #444)', borderRadius: 8 }}>{e.id}</div>
    ))}
  </div>
)

const meta = {
  component: SettingsIndex,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { entries },
  render: (args) => (
    <div style={{ display: 'grid', gridTemplateColumns: '1fr 220px', gap: 24 }}>
      <Cards />
      <SettingsIndex {...args} />
    </div>
  ),
} satisfies Meta<typeof SettingsIndex>

export default meta
type Story = StoryObj<typeof meta>

export const Rail: Story = {
  play: async ({ canvas }) => {
    const nav = within(await canvas.findByRole('navigation', { name: 'Sections on this tab' }))
    await seeRoles(nav, 'button', 'Root folders', 'Recycle bin')
    await waitFor(() => expect(nav.getAllByRole('button').filter((b) => b.getAttribute('aria-current') === 'location')).toHaveLength(1))
  },
}

export const SingleEntryHidesItself: Story = {
  args: { entries: entries.slice(0, 1) },
  play: async ({ canvas }) => { await noRole(canvas, 'navigation', 'Sections on this tab') },
}

export const JumpMenu: Story = {
  ...phoneViewport,
  render: (args) => <div><SettingsJump {...args} /><Cards /></div>,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /\S/)
    await seeRole(bodyOf(canvasElement), 'menuitem', 'Metadata database')
  },
}
