import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { seeText, textPlay, type Scope } from '../../.storybook/storyHelpers'
import { AppearancePicker } from './AppearancePicker'

const meta = { component: AppearancePicker, tags: ['ai-generated'] } satisfies Meta<typeof AppearancePicker>
export default meta
type Story = StoryObj<typeof meta>
const groupOf = async (c: Scope, name: string) => within(await c.findByRole('radiogroup', { name }))

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    const next = (await (await groupOf(canvas, 'Accent')).findAllByRole('radio')).find((r) => r.getAttribute('aria-checked') === 'false')!
    await userEvent.click(next)
    await waitFor(() => expect(next).toHaveAttribute('aria-checked', 'true'))
  },
}
export const KeyboardAcrossGroups: Story = {
  globals: { background: 'oled' },
  play: async ({ canvas, userEvent }) => {
    const g = await groupOf(canvas, 'Background')
    await seeText(g, 'Dark')
    const oled = await g.findByRole('radio', { name: 'OLED black' })
    await waitFor(() => expect(g.getAllByRole('radio')).toHaveLength(9))
    oled.focus()
    await userEvent.keyboard('{ArrowRight}')
    const light = await g.findByRole('radio', { name: 'Light' })
    await waitFor(() => { expect(light).toHaveAttribute('aria-checked', 'true'); expect(light).toHaveFocus() })
  },
}
export const LightGroundSelected: Story = {
  globals: { background: 'paper' },
  play: async ({ canvas }) => {
    const g = await groupOf(canvas, 'Background')
    await waitFor(() => expect(g.getByRole('radio', { name: 'Paper' })).toHaveAttribute('aria-checked', 'true'))
  },
}
export const WithBackgroundHints: Story = {
  args: { backgroundHints: { tinted: { label: 'Default' }, night: { label: 'Dim', muted: true } } },
  play: textPlay('Dim'),
}
