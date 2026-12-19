import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { bodyOf, clickBtn, clickText, seeRole, textPlay, withMaxWidth } from '../../.storybook/storyHelpers'
import { NamingFormatInput } from './NamingFormatInput'

const meta = {
  component: NamingFormatInput, tags: ['ai-generated'], parameters: { layout: 'padded' }, decorators: [withMaxWidth(520)],
  args: {
    label: 'Series folder format', description: 'Used when adding a series, importing one, or renaming its folder',
    value: '{Series TitleYear}', example: 'Lanterns Over Kasumi (2021)', onChange: () => {}, onCommit: fn(),
  },
  render: function Render(args) {
    const [value, setValue] = useState(args.value)
    return <NamingFormatInput {...args} value={value} onChange={setValue} />
  },
} satisfies Meta<typeof NamingFormatInput>
export default meta
type Story = StoryObj<typeof meta>

export const WithExample: Story = { play: textPlay('Example: Lanterns Over Kasumi (2021)') }
export const WithError: Story = { args: { value: '{Series Title', example: undefined, error: 'The token is not closed.' }, play: textPlay('The token is not closed.') }
export const CommitsOnBlur: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Series folder format' }), ' x')
    await userEvent.tab()
    await waitFor(() => expect(args.onCommit).toHaveBeenCalled())
  },
}
export const TokenPickerInsertsTokens: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'Series folder format tokens')
    await seeRole(b, 'dialog')
    await clickText(b, userEvent, 'Aoi Mizuhara')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onCommit).toHaveBeenCalled())
    await expect(((await canvas.findByRole('textbox', { name: 'Series folder format' })) as HTMLInputElement).value).toContain('{Series Author}')
  },
}
