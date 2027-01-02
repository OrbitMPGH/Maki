import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { discoverPage } from '../../.storybook/mocks/discover'
import { pastTheClaimWindow, toastsSaying } from '../../.storybook/mocks/toasts'
import type { CatalogueCredit } from '../api/hooks'
import { CreditPicker } from './CreditPicker'

const meta = {
  component: CreditPicker,
  tags: ['ai-generated'],
  args: { value: [], onChange: fn() },
  render: function Render(args) {
    const [value, setValue] = useState<CatalogueCredit[]>(args.value)
    return (
      <div style={{ maxWidth: 440 }}>
        <CreditPicker
          value={value}
          onChange={(next) => {
            setValue(next)
            args.onChange(next)
          }}
        />
      </div>
    )
  },
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof CreditPicker>

export default meta
type Story = StoryObj<typeof meta>

export const Empty: Story = {}

export const SearchAndPick: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText('Creators and publishers'), 'Aoi')
    const option = await within(canvasElement.ownerDocument.body).findByRole('option', { name: /Aoi/ }, { timeout: 4000 })
    await userEvent.click(option)
    await waitFor(() => expect(args.onChange).toHaveBeenCalledWith([expect.objectContaining({ name: expect.stringContaining('Aoi') })]))
  },
}

export const WithPickedCredits: Story = {
  args: {
    value: [
      { name: 'Studio Lark', role: 'studio' },
      { name: 'Mio Tachibana' },
      { name: 'Aoi Mizuhara', role: 'author' },
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Studio Lark (Publisher)')).toBeVisible()
    await expect(await canvas.findByText('Mio Tachibana')).toBeVisible()
    await expect(await canvas.findByText('Aoi Mizuhara (Story)')).toBeVisible()
  },
}

/** A failed search says why in the dropdown, not "No matches", and does not also toast. */
export const SearchFails: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/credits'), () => failWith(500, 'Credit index unavailable'))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText('Creators and publishers'), 'Aoi')
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Credit index unavailable', {}, { timeout: 4000 })).toBeVisible()
    await expect(body.queryByText('No matches')).toBeNull()
    await pastTheClaimWindow()
    await expect(toastsSaying('Credit index unavailable')).toHaveLength(0)
  },
}
