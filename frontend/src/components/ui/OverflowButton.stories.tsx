import { Menu } from '@mantine/core'
import { clickBtn, rolePlay, seeRole, type Meta, type StoryObj } from '@sb/storyHelpers'
import { OverflowButton } from './OverflowButton'

const meta = { component: OverflowButton, tags: ['ai-generated'] } satisfies Meta<typeof OverflowButton>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = { play: rolePlay('button', 'More actions') }
export const NamedForARow: Story = { args: { 'aria-label': 'Actions for Chapter 12' }, play: rolePlay('button', 'Actions for Chapter 12') }
export const MenuTarget: Story = {
  render: () => <Menu withinPortal={false}><Menu.Target><OverflowButton /></Menu.Target><Menu.Dropdown><Menu.Item>Edit</Menu.Item></Menu.Dropdown></Menu>,
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'More actions'); await seeRole(canvas, 'menuitem', 'Edit') },
}
