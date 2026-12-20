import { useState } from 'react'
import { clickBtn, expect, roleAttr, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { ContentRatingCards } from './ContentRatingCards'

const meta = {
  component: ContentRatingCards, tags: ['ai-generated'], args: { value: 'suggestive', onChange: () => {} },
  render: function Render(args) { const [value, setValue] = useState(args.value); return <ContentRatingCards value={value} onChange={setValue} /> },
} satisfies Meta<typeof ContentRatingCards>
export default meta
type Story = StoryObj<typeof meta>
export const Suggestive: Story = {
  play: async ({ canvas, userEvent }) => {
    await roleAttr(canvas, 'button', /Suggestive/, 'aria-pressed', 'true')
    await clickBtn(canvas, userEvent, /Erotica/)
    await wf(() => {
      expect(canvas.getByRole('button', { name: /Erotica/ })).toHaveAttribute('aria-pressed', 'true')
      expect(canvas.getByRole('button', { name: /Suggestive/ })).toHaveAttribute('aria-pressed', 'false')
    })
  },
}
export const SafeOnly: Story = { args: { value: 'safe' } }
export const Everything: Story = { args: { value: 'pornographic' } }
