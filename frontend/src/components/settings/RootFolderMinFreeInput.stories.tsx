import { spyJson } from '@sb/mocks/api'
import { calledWith, expect, fn, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { RootFolderMinFreeInput } from './RootFolderMinFreeInput'

const GB = 1024 ** 3
const folder = { id: 3, path: '/mnt/ssd/manga', freeSpace: 42 * GB, accessible: true, minFreeBytes: null, defaultMinFreeBytes: 5 * GB }
const label = 'Free space to keep on /mnt/ssd/manga'
const meta = { component: RootFolderMinFreeInput, tags: ['ai-generated'], parameters: { layout: 'padded' }, args: { folder } } satisfies Meta<typeof RootFolderMinFreeInput>

export default meta
type Story = StoryObj<typeof meta>
const onSave = fn()
export const DefaultThreshold: Story = {
  play: async ({ canvas }) => { const input = await canvas.findByRole('textbox', { name: label }); await wf(() => expect(input).toHaveValue('5 GB')) },
}
export const SavesOnBlur: Story = {
  parameters: { msw: [spyJson('put', '/rootfolder/:id/minfree', (b, p) => onSave(Number(p.id), b), { ...folder, minFreeBytes: 20 * GB })] },
  beforeEach: () => onSave.mockClear(),
  play: async ({ canvas, userEvent }) => {
    const input = await canvas.findByRole('textbox', { name: label })
    await userEvent.clear(input)
    await userEvent.type(input, '20')
    await userEvent.tab()
    await calledWith(onSave, 3, { minFreeBytes: 20 * GB })
  },
}
export const ZeroNeverHolds: Story = {
  args: { folder: { ...folder, minFreeBytes: 0 } },
  play: async ({ canvas }) => { const input = await canvas.findByRole('textbox', { name: label }); await wf(() => expect(input).toHaveValue('0 GB')) },
}
