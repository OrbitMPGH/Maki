import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent } from 'storybook/test'
import { clickBtn, noRole } from '../../../.storybook/storyHelpers'
import { SearchInput, type SearchInputProps } from './SearchInput'

function Controlled(args: SearchInputProps) {
  const [value, setValue] = useState(args.value)
  return <SearchInput {...args} value={value} onChange={(e) => setValue(e.currentTarget.value)} onClear={() => setValue('')} />
}

const meta = {
  component: SearchInput, tags: ['ai-generated'], render: (args) => <Controlled {...args} />,
  args: { value: '', onClear: () => {}, placeholder: 'Search titles', 'aria-label': 'Search titles' },
} satisfies Meta<typeof SearchInput>

export default meta
type Story = StoryObj<typeof meta>

export const Empty: Story = { play: async ({ canvas }) => noRole(canvas, 'button', 'Clear search') }
export const ClearsText: Story = {
  play: async ({ canvas }) => {
    const input = await canvas.findByRole('textbox', { name: 'Search titles' })
    await userEvent.type(input, 'berserk'); await clickBtn(canvas, userEvent, 'Clear search')
    await expect(input).toHaveValue('')
  },
}
