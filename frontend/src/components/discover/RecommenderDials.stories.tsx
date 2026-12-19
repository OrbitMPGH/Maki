import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { SimpleGrid } from '@mantine/core'
import { seeText, textPlay } from '../../../.storybook/storyHelpers'
import { RecommenderDials } from './RecommenderDials'

const meta = {
  component: RecommenderDials, tags: ['ai-generated'], parameters: { layout: 'padded' },
  args: { obscurity: 0, diversity: 0, setObscurity: () => {}, setDiversity: () => {} },
  render: function Render(args) {
    const [obscurity, setObscurity] = useState(args.obscurity)
    const [diversity, setDiversity] = useState(args.diversity)
    return (
      <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="lg" style={{ maxWidth: 720 }}>
        <RecommenderDials obscurity={obscurity} setObscurity={setObscurity} diversity={diversity} setDiversity={setDiversity} />
      </SimpleGrid>
    )
  },
} satisfies Meta<typeof RecommenderDials>
export default meta
type Story = StoryObj<typeof meta>

export const Balanced: Story = { play: textPlay('Obscurity: balanced', 'Variety: closest matches') }
export const HiddenGemsAndVaried: Story = {
  args: { obscurity: 0.75, diversity: 0.6 },
  play: textPlay('Obscurity: hidden gems (+0.75)', 'Variety: spread out (0.60)'),
}
export const Mainstream: Story = { args: { obscurity: -0.5 }, play: textPlay('Obscurity: mainstream (-0.50)') }
export const MoveTheDials: Story = {
  play: async ({ canvas, userEvent }) => {
    const [obscurity] = await canvas.findAllByRole('slider')
    obscurity.focus()
    await userEvent.keyboard('{ArrowRight}{ArrowRight}')
    await seeText(canvas, 'Obscurity: hidden gems (+0.50)')
  },
}
