import type { Meta, StoryObj } from '@storybook/react-vite'
import { Text } from '@mantine/core'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import type { MangaBakaTag } from '../../api/hooks'
import { TagBuckets } from '../TagBuckets'
import { GlossaryText } from './Glossary'

const raw = [
  'After his senpai vanishes during the Sengoku period, a shy kouhai named Shota Aikawa joins a wandering ronin.',
  'The senpai left one clue: a scroll from **Hanagumo Youkai Kitan**, and a note that the qi of the mountain is failing.',
  'Ritsu Sengoku, a rival from his old dojo, follows them.',
].join(' ')

const text = raw.replace(/\*\*/g, '')

const tag = (name: string, weight: string): MangaBakaTag => ({ name, weight, description: null, isSpoiler: false })

const tags: MangaBakaTag[] = [
  tag('Older Uke Younger Seme', 'core'),
  tag('Senpai-Kouhai Relationship', 'defining'),
  tag('Travel', 'defining'),
  tag('Shounen', 'recurrent'),
]

function Demo({ seriesTags }: { seriesTags: string[] }) {
  return (
    <div style={{ maxWidth: 640, display: 'grid', gap: 24 }}>
      <Text size="sm" c="var(--ink-3)" style={{ lineHeight: 1.66 }}>
        <GlossaryText text={text} tags={seriesTags} raw={raw} />
      </Text>
      <TagBuckets tags={tags} />
    </div>
  )
}

const meta = {
  component: Demo,
  tags: ['ai-generated'],
  args: { seriesTags: tags.map((t) => t.name) },
} satisfies Meta<typeof Demo>

export default meta
type Story = StoryObj<typeof meta>

const underlined = (root: HTMLElement) => [...root.querySelectorAll('.gloss-word')].map((el) => el.textContent)

export const Synopsis: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await canvas.findByText('senpai')
    // Lowercase words only, each once; names ("Shota", "Ritsu Sengoku") and the bold title are left
    // alone, the era only before "period", and qi only on a martial arts series.
    await waitFor(() =>
      expect(underlined(canvasElement)).toEqual([
        'senpai',
        'Sengoku',
        'kouhai',
        'ronin',
        'Uke',
        'Seme',
        'Senpai',
        'Kouhai',
        'Shounen',
      ]),
    )
  },
}

export const HoverCard: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.hover(await canvas.findByText('Uke'))
    const body = within(document.body)
    await body.findByText('The more passive or receiving partner in a male couple.')
    await body.findByText('The more active or leading partner in a male couple.')
    await body.findByText('受け')
  },
}

/** A word is a button: focus opens the card, Escape closes it, and Enter opens it again without leaving the word. */
export const KeyboardToggle: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    const word = await canvas.findByRole('button', { name: 'ronin' })
    await expect(word).toHaveAccessibleDescription('Ronin: A samurai with no master.')
    for (let i = 0; i < 20 && document.activeElement !== word; i++) await userEvent.tab()
    await expect(word).toHaveFocus()
    await waitFor(() => expect(word).toHaveAttribute('aria-expanded', 'true'))
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(word).toHaveAttribute('aria-expanded', 'false'))
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(word).toHaveAttribute('aria-expanded', 'true'))
    await expect(await within(document.body).findByText('A samurai with no master.')).toBeVisible()
    await userEvent.keyboard(' ')
    await waitFor(() => expect(word).toHaveAttribute('aria-expanded', 'false'))
  },
}

export const MartialArtsSeries: Story = {
  args: { seriesTags: [...tags.map((t) => t.name), 'Martial Arts'] },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await waitFor(() => expect(canvas.getByText('qi')).toHaveClass('gloss-word'))
  },
}

function Edges() {
  const raw =
    "He reads **senpai** stories and greets his senpai's friend. Not mahou. shoujo manga is fine. " +
    'Set **in** a ronin town, it is a boys-love story.'
  return (
    <Text size="sm">
      <GlossaryText text={raw.replace(/\*\*/g, '')} tags={[]} raw={raw} />
    </Text>
  )
}

/**
 * A bold word skips only that occurrence and only as a whole word, a possessive still matches, no
 * phrase spans a full stop, and a spelled-out acronym matches in lowercase.
 */
export const MatcherEdges: StoryObj<typeof Edges> = {
  render: () => <Edges />,
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(underlined(canvasElement)).toEqual(['senpai', 'shoujo', 'ronin', 'boys-love']))
  },
}
