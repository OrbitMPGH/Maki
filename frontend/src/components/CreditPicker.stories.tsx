import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { getFail } from '../../.storybook/mocks/api'
import { discoverPage } from '../../.storybook/mocks/discover'
import { pastTheClaimWindow, toastsSaying } from '../../.storybook/mocks/toasts'
import { bodyOf, calledWith, noText, textPlay, withMaxWidth } from '../../.storybook/storyHelpers'
import type { CatalogueCredit } from '../api/hooks'
import { CreditPicker } from './CreditPicker'

const meta = {
  component: CreditPicker, tags: ['ai-generated'], args: { value: [], onChange: fn() },
  decorators: [withMaxWidth(440)], parameters: { layout: 'padded', msw: discoverPage() },
  render: function Render(args) {
    const [value, setValue] = useState<CatalogueCredit[]>(args.value)
    return <CreditPicker value={value} onChange={(next) => { setValue(next); args.onChange(next) }} />
  },
} satisfies Meta<typeof CreditPicker>
export default meta
type Story = StoryObj<typeof meta>

export const Empty: Story = {}
export const SearchAndPick: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText('Creators and studios'), 'Aoi')
    await userEvent.click(await bodyOf(canvasElement).findByRole('option', { name: /Aoi/ }, { timeout: 4000 }))
    await calledWith(args.onChange, [expect.objectContaining({ name: expect.stringContaining('Aoi') })])
  },
}
export const WithPickedCredits: Story = {
  args: { value: [{ name: 'Studio Lark', role: 'studio' }, { name: 'Mio Tachibana' }, { name: 'Aoi Mizuhara', role: 'author' }] },
  play: textPlay('Studio Lark (Studio)', 'Mio Tachibana', 'Aoi Mizuhara (Story)'),
}
export const SearchFails: Story = {
  parameters: { msw: discoverPage(getFail('/recommendations/credits', 500, 'Credit index unavailable')) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText('Creators and studios'), 'Aoi')
    const b = bodyOf(canvasElement)
    await expect(await b.findByText('Credit index unavailable', {}, { timeout: 4000 })).toBeVisible()
    await noText(b, 'No matches')
    await pastTheClaimWindow()
    await expect(toastsSaying('Credit index unavailable')).toHaveLength(0)
  },
}
