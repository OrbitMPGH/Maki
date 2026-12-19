import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { clickBtn, seeText, withMaxWidth } from '../../.storybook/storyHelpers'
import { RequestForm } from './RequestForm'

const meta = {
  component: RequestForm, tags: ['ai-generated'], decorators: [withMaxWidth(420)],
  args: { chapterStart: '', chapterEnd: '', note: '', pending: false, onChapterStart: fn(), onChapterEnd: fn(), onNote: fn(), onSubmit: fn() },
  render: function Render(args) {
    const [s, setS] = useState({ chapterStart: args.chapterStart, chapterEnd: args.chapterEnd, note: args.note })
    const set = <K extends keyof typeof s>(k: K, cb: (v: (typeof s)[K]) => void) => (v: (typeof s)[K]) => { setS((p) => ({ ...p, [k]: v })); cb(v) }
    return <RequestForm {...args} {...s} onChapterStart={set('chapterStart', args.onChapterStart)} onChapterEnd={set('chapterEnd', args.onChapterEnd)} onNote={set('note', args.onNote)} />
  },
} satisfies Meta<typeof RequestForm>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText('From'), '12')
    await userEvent.type(await canvas.findByLabelText('To'), '40')
    await userEvent.type(await canvas.findByLabelText('Note (optional)'), 'The scanlation group is the one I follow')
    await clickBtn(canvas, userEvent, 'Request series')
    await expect(args.onSubmit).toHaveBeenCalledOnce()
    await waitFor(() => expect(args.onChapterStart).toHaveBeenLastCalledWith(12))
  },
}
export const Prefilled: Story = { args: { chapterStart: 5, chapterEnd: 5, note: 'Just this one chapter, please.', label: 'Request chapter' } }
export const Dense: Story = { args: { dense: true }, render: (args) => <div style={{ width: 215 }}><RequestForm {...args} /></div> }
export const Pending: Story = { args: { pending: true, chapterStart: 1, chapterEnd: 10 } }
export const BackwardsRange: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText('From'), '40'); await userEvent.type(await canvas.findByLabelText('To'), '12')
    await seeText(canvas, 'Must be at least From')
    await expect(canvas.getByRole('button', { name: 'Request series' })).toBeDisabled()
    await expect(args.onSubmit).not.toHaveBeenCalled()
  },
}
