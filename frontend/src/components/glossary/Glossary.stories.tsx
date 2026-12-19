import type { Meta, StoryObj } from '@storybook/react-vite'
import { Text } from '@mantine/core'
import { expect, waitFor } from 'storybook/test'
import type { MangaBakaTag } from '../../api/hooks'
import { bodyOf, seeText } from '../../../.storybook/storyHelpers'
import { TagBuckets } from '../TagBuckets'
import { GlossaryText } from './Glossary'

const raw =
  'After his senpai vanishes during the Sengoku period, a shy kouhai named Shota Aikawa joins a wandering ronin. ' +
  'The senpai left one clue: a scroll from **Hanagumo Youkai Kitan**, and a note that the qi of the mountain is failing. ' +
  'Ritsu Sengoku, a rival from his old dojo, follows them.'
const tags: MangaBakaTag[] = (
  [['Older Uke Younger Seme', 'core'], ['Senpai-Kouhai Relationship', 'defining'], ['Travel', 'defining'], ['Shounen', 'recurrent']] as const
).map(([name, weight]) => ({ name, weight, description: null, isSpoiler: false }))
const Demo = ({ seriesTags }: { seriesTags: string[] }) => (
  <div style={{ maxWidth: 640, display: 'grid', gap: 24 }}>
    <Text size="sm" c="var(--ink-3)" style={{ lineHeight: 1.66 }}><GlossaryText text={raw.replace(/\*\*/g, '')} tags={seriesTags} raw={raw} /></Text>
    <TagBuckets tags={tags} />
  </div>
)
const meta = { component: Demo, tags: ['ai-generated'], args: { seriesTags: tags.map((t) => t.name) } } satisfies Meta<typeof Demo>
export default meta
type Story = StoryObj<typeof meta>
const underlined = (root: HTMLElement) => [...root.querySelectorAll('.gloss-word')].map((el) => el.textContent)

export const Synopsis: Story = {
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByText('senpai')
    await waitFor(() => expect(underlined(canvasElement)).toEqual(['senpai', 'Sengoku', 'kouhai', 'ronin', 'Uke', 'Seme', 'Senpai', 'Kouhai', 'Shounen']))
  },
}
export const HoverCard: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.hover(await canvas.findByText('Uke'))
    const body = bodyOf()
    for (const s of ['The more passive or receiving partner in a male couple.', 'The more active or leading partner in a male couple.', '受け']) await body.findByText(s)
  },
}
export const KeyboardToggle: Story = {
  play: async ({ canvas, userEvent }) => {
    const word = await canvas.findByRole('button', { name: 'ronin' })
    await expect(word).toHaveAccessibleDescription('Ronin: A samurai with no master.')
    for (let i = 0; i < 20 && document.activeElement !== word; i++) await userEvent.tab()
    await expect(word).toHaveFocus()
    const expanded = (v: 'true' | 'false') => waitFor(() => expect(word).toHaveAttribute('aria-expanded', v))
    const press = async (key: string, v: 'true' | 'false') => { await userEvent.keyboard(key); await expanded(v) }
    await expanded('true')
    await press('{Escape}', 'false')
    await press('{Enter}', 'true')
    await seeText(bodyOf(), 'A samurai with no master.')
    await press(' ', 'false')
  },
}
export const MartialArtsSeries: Story = {
  args: { seriesTags: [...tags.map((t) => t.name), 'Martial Arts'] },
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getByText('qi')).toHaveClass('gloss-word')) },
}
const edgeRaw = "He reads **senpai** stories and greets his senpai's friend. Not mahou. shoujo manga is fine. Set **in** a ronin town, it is a boys-love story."
const Edges = () => <Text size="sm"><GlossaryText text={edgeRaw.replace(/\*\*/g, '')} tags={[]} raw={edgeRaw} /></Text>
export const MatcherEdges: StoryObj<typeof Edges> = {
  render: () => <Edges />,
  play: async ({ canvasElement }) => { await waitFor(() => expect(underlined(canvasElement)).toEqual(['senpai', 'shoujo', 'ronin', 'boys-love'])) },
}
