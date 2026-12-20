import { getJson } from '@sb/mocks/api'
import { clickBtn, expect, fn, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import ShortcutSheet from './ShortcutSheet'

const meta = {
  component: ShortcutSheet, tags: ['ai-generated'], parameters: { layout: 'fullscreen' }, args: { rtl: true, onClose: fn() },
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof ShortcutSheet>

export default meta
type Story = StoryObj<typeof meta>
export const RightToLeft: Story = {
  play: async ({ canvas }) => {
    const dialog = await canvas.findByRole('dialog', { name: 'Keyboard shortcuts' })
    await wf(() => expect(dialog).toBeVisible())
    await wf(() => expect(canvas.getByText('Next page').closest('div')).toHaveTextContent('←'))
  },
}
export const LeftToRight: Story = { args: { rtl: false }, play: async ({ canvas }) => { await wf(() => expect(canvas.getByText('Next page').closest('div')).toHaveTextContent('→')) } }
export const ListsTheBookmarkKeys: Story = {
  play: async ({ canvas }) => {
    await expect((await canvas.findByText('Previous bookmark')).closest('div')).toHaveTextContent(',')
    await expect(canvas.getByText('Next bookmark').closest('div')).toHaveTextContent('.')
    await expect(canvas.getByText('Leave the reader')).toBeVisible()
  },
}
export const ShowsReboundKeys: Story = {
  parameters: { msw: [getJson('/settings/shortcuts', { bindings: { 'reader.next': ['j'], 'reader.bookmark': [] } })] },
  play: async ({ canvas }) => {
    await wf(() => expect(canvas.getByText('Next page').closest('div')).toHaveTextContent('J'))
    await expect(canvas.getByText('Next page').closest('div')).not.toHaveTextContent('←')
    await expect(canvas.getByText('Bookmark this page').closest('div')).toHaveTextContent('No key')
  },
}
export const ClosesFromTheButton: Story = {
  play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Close'); await expect(args.onClose).toHaveBeenCalledOnce() },
}
export const EvenColumns: Story = {
  play: async ({ canvas, canvasElement }) => {
    await wf(() => expect(canvas.getByRole('dialog', { name: 'Keyboard shortcuts' })).toBeVisible())
    const heights = new Map<number, number>()
    for (const s of canvasElement.querySelectorAll<HTMLElement>('.reader-shortcuts-groups section')) {
      const box = s.getBoundingClientRect()
      const x = Math.round(box.left)
      heights.set(x, (heights.get(x) ?? 0) + box.height)
    }
    const [a, b] = [...heights.values()]
    await expect(heights.size).toBe(2)
    await expect(Math.min(a, b) / Math.max(a, b)).toBeGreaterThan(0.7)
  },
}
