import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Badge } from '@mantine/core'
import { isChecked, textPlay, withMaxWidth } from '../../.storybook/storyHelpers'
import { PriorityList } from './PriorityList'

const names: Record<string, string> = { mangadex: 'MangaDex', comick: 'Comick', asurascans: 'Asura Scans', weebcentral: 'Weeb Central' }
const meta = {
  component: PriorityList, tags: ['ai-generated'], parameters: { layout: 'padded' }, decorators: [withMaxWidth(420)],
  args: {
    items: ['mangadex', 'comick', 'asurascans', 'weebcentral'], disabled: ['weebcentral'], onChange: () => {},
    renderLabel: (id) => names[id] ?? id, toggleLabel: (id) => `Use ${names[id] ?? id}`,
  },
  render: function Render(args) {
    const [state, setState] = useState({ items: args.items, disabled: args.disabled })
    return <PriorityList {...args} items={state.items} disabled={state.disabled} onChange={(items, disabled) => setState({ items, disabled })} />
  },
} satisfies Meta<typeof PriorityList>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {}
export const ToggleARowOff: Story = {
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Use Comick' })
    await isChecked(canvas, 'switch', 'Use Comick')
    await userEvent.click(toggle)
    await isChecked(canvas, 'switch', 'Use Comick', false)
    await isChecked(canvas, 'switch', 'Use Weeb Central', false)
  },
}
export const WithExtras: Story = {
  args: { renderExtra: (id) => (id === 'asurascans' ? <Badge size="xs" variant="light">Needs FlareSolverr</Badge> : null) },
  play: textPlay('Needs FlareSolverr'),
}
