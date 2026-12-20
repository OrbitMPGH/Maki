import { useState } from 'react'
import { bodyOf, clickText, dialogOf, expect, fn, seeRole, seeText, type Meta, type StoryObj } from '@sb/storyHelpers'
import { NamingTokenModal } from './NamingTokenModal'

const meta = {
  component: NamingTokenModal, tags: ['ai-generated'], parameters: { layout: 'fullscreen' }, args: { opened: true, onClose: fn(), format: '{Series TitleYear}', onChange: () => {} },
  render: function Render(args) { const [format, setFormat] = useState(args.format); return <NamingTokenModal {...args} format={format} onChange={setFormat} /> },
} satisfies Meta<typeof NamingTokenModal>
export default meta
type Story = StoryObj<typeof meta>
export const Opened: Story = { play: async ({ canvasElement }) => { const b = bodyOf(canvasElement); await seeRole(b, 'dialog'); await seeText(b, '{Series Author}') } }
export const PickingATokenAppendsIt: Story = {
  args: { format: '{Series Title} - ' },
  play: async ({ canvasElement, userEvent }) => {
    const d = await dialogOf(undefined, canvasElement)
    await clickText(d, userEvent, '12')
    await expect(await d.findByDisplayValue(/\{Series Title\} - .*\{Chapter\}/)).toBeVisible()
  },
}
export const Closed: Story = { args: { opened: false } }
