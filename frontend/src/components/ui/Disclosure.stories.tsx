import { useState } from 'react'
import { Checkbox, Stack } from '@mantine/core'
import { expect, seeRole, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { Disclosure } from './Disclosure'

const meta = {
  component: Disclosure, tags: ['ai-generated'],
  args: { title: 'Status', opened: false, onToggle: () => {}, children: <Stack gap="xs"><Checkbox label="Ongoing" defaultChecked /><Checkbox label="Completed" /><Checkbox label="Hiatus" /></Stack> },
  render: function Render(args) { const [opened, setOpened] = useState(args.opened); return <Disclosure {...args} opened={opened} onToggle={() => setOpened((o) => !o)} /> },
} satisfies Meta<typeof Disclosure>

export default meta
type Story = StoryObj<typeof meta>
export const Closed: Story = {
  args: { count: 1, countLabel: '1 filter set', summary: 'Ongoing' },
  play: async ({ canvas, userEvent }) => {
    const head = await canvas.findByRole('button', { name: /status/i })
    await wf(() => expect(head).toHaveAttribute('aria-expanded', 'false'))
    await expect(await canvas.findByText('Ongoing', { selector: '.disclosure-summary' })).toBeVisible()
    await userEvent.click(head); await wf(() => expect(head).toHaveAttribute('aria-expanded', 'true'))
    await seeRole(canvas, 'checkbox', 'Completed')
  },
}
export const Open: Story = { args: { opened: true } }
