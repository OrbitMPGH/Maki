import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { bodyOf, noRole, noText, seeText, textPlay, withMaxWidth } from '../../.storybook/storyHelpers'
import type { MangaBakaTag } from '../api/hooks'
import { TagBuckets } from './TagBuckets'

const tag = (name: string, weight: string, extra: Partial<MangaBakaTag> = {}): MangaBakaTag => ({ name, weight, description: null, isSpoiler: false, ...extra })
const sample: MangaBakaTag[] = [
  tag('Found Family', 'core', { description: 'Strangers who end up relying on each other like relatives.' }),
  tag('Travel', 'core'), tag('Magic', 'defining'), tag('Festival', 'defining'),
  tag('Lamplighters', 'defining', { description: 'A character whose job is tending lamps.' }),
  tag('Amnesia', 'recurrent'), tag('Seasonal Cycle', 'recurrent'), tag('Caravan', 'recurrent'),
  tag('Unreliable Memory', 'incidental', { isSpoiler: true, description: 'The narrator has been wrong about the first winter.' }),
  tag('Tea', 'incidental'), tag('Dream Sequence', 'incidental', { isSpoiler: true }),
]
const crowded: MangaBakaTag[] = [
  tag('Core Theme', 'core'), tag('Character Who Bullies the One They Love Without Realising It', 'defining'),
  ...Array.from({ length: 90 }, (_, i) => tag(`Incidental Detail ${i + 1}`, 'incidental')),
]
const meta = { component: TagBuckets, tags: ['ai-generated'], args: { tags: sample }, decorators: [withMaxWidth(640)], parameters: { layout: 'padded' } } satisfies Meta<typeof TagBuckets>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('Core', 'Incidental', 'Found Family') }
export const SpoilerTooltip: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await noText(canvas, 'Unreliable Memory')
    const toggle = await canvas.findByRole('button', { name: '2 spoiler tags' })
    await userEvent.click(toggle)
    await waitFor(() => expect(toggle).toHaveAttribute('aria-expanded', 'true'))
    await userEvent.hover(await canvas.findByText('Unreliable Memory'))
    const tip = await bodyOf(canvasElement).findByText('Spoiler: The narrator has been wrong about the first winter.')
    await waitFor(() => expect(tip).toBeVisible())
  },
}
export const SpoilerKeyboardReveal: Story = {
  play: async ({ canvas, userEvent }) => {
    await noText(canvas, 'Dream Sequence')
    const toggle = await canvas.findByRole('button', { name: '2 spoiler tags' })
    toggle.focus()
    await userEvent.keyboard('{Enter}')
    await seeText(canvas, 'Dream Sequence', 'Unreliable Memory')
    await userEvent.keyboard(' ')
    await waitFor(() => expect(canvas.queryByText('Dream Sequence')).toBeNull())
  },
}
export const ManyTagsAllShown: Story = {
  args: { tags: crowded },
  play: async ({ canvas }) => { await seeText(canvas, 'Incidental Detail 90'); await noRole(canvas, 'button', /more/) },
}
export const UnknownWeight: Story = { args: { tags: [...sample.slice(0, 3), tag('Uncategorised Oddity', 'mystery')] }, play: textPlay('Other') }
export const OneBucket: Story = { args: { tags: sample.filter((t) => t.weight === 'core') } }
export const NoTags: Story = { args: { tags: [] } }
