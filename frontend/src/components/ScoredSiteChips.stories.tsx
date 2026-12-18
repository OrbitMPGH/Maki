import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { ScoredSiteChips } from './ScoredSiteChips'

const meta = {
  component: ScoredSiteChips,
  tags: ['ai-generated'],
  parameters: { layout: 'centered' },
  args: {
    links: [
      { site: 'myanimelist', url: 'https://myanimelist.net/manga/1', score: 8.1 },
      { site: 'mangadex', url: 'https://mangadex.org/title/1' },
      { site: 'mangaupdates', url: 'https://www.mangaupdates.com/series/1', score: 7.9 },
    ],
    // AniList rated it but has no page here, so its chip is not a link.
    sourceRatings: [{ source: 'AniList', rating: 85 }],
  },
} satisfies Meta<typeof ScoredSiteChips>

export default meta
type Story = StoryObj<typeof meta>

export const ScoresBeforeBareMarks: Story = {
  play: async ({ canvasElement }) => {
    const chips = [...canvasElement.querySelectorAll('.site-chip')]
    // Every chip with a number comes before the one without, whether or not it links anywhere.
    const scored = chips.map((chip) => chip.querySelector('.tnum') !== null)
    await expect(scored).toEqual([true, true, true, false])
  },
}
