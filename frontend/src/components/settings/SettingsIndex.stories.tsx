import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { SettingsIndex, SettingsStrip } from './SettingsIndex'

const places = ['Folders', 'Names and files', 'Pages in the reader', 'New series', 'Catalogue data', 'Deleted and replaced files'].map((label, i) => ({ anchor: `section-${i}`, label }))

// The index tracks real elements by their id, so the stories give it something to track.
const Cards = () => (
  <div style={{ display: 'flex', flexDirection: 'column', gap: 24, minHeight: 600 }}>
    {places.map((p) => (
      <div key={p.anchor} id={p.anchor} style={{ height: 320, padding: 24, border: '1px solid var(--line, #444)', borderRadius: 8 }}>
        {p.label}
      </div>
    ))}
  </div>
)

const meta = {
  component: SettingsIndex,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { places },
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
    await expect(await nav.findByRole('button', { name: 'Folders' })).toBeVisible()
    await expect(await nav.findByRole('button', { name: 'Deleted and replaced files' })).toBeVisible()
    // The card being read is announced as the current one, as the strip does.
    await waitFor(() => expect(nav.getAllByRole('button').filter((b) => b.getAttribute('aria-current') === 'location')).toHaveLength(1))
  },
}

export const SingleEntryHidesItself: Story = {
  args: { places: places.slice(0, 1) },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('navigation', { name: 'Sections on this tab' })).toBeNull()
  },
}

export const Strip: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  render: (args) => (
    <div>
      <SettingsStrip {...args} />
      <Cards />
    </div>
  ),
  play: async ({ canvas, userEvent }) => {
    const last = await canvas.findByRole('button', { name: 'Deleted and replaced files' })
    await userEvent.click(last)
    await waitFor(() => expect(last).toHaveAttribute('aria-current', 'location'))
    await expect(canvas.getAllByRole('button').filter((b) => b.hasAttribute('aria-current'))).toHaveLength(1)
  },
}
