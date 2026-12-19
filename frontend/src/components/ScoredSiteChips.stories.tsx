import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { ScoredSiteChips } from './ScoredSiteChips'

const meta = {
  component: ScoredSiteChips, tags: ['ai-generated'], parameters: { layout: 'centered' },
  args: {
    links: [{ site: 'myanimelist', url: 'https://myanimelist.net/manga/1', score: 8.1 }, { site: 'mangadex', url: 'https://mangadex.org/title/1' }, { site: 'mangaupdates', url: 'https://www.mangaupdates.com/series/1', score: 7.9 }],
    sourceRatings: [{ source: 'AniList', rating: 85 }],
  },
} satisfies Meta<typeof ScoredSiteChips>
export default meta
type Story = StoryObj<typeof meta>

export const ScoresBeforeBareMarks: Story = {
  play: async ({ canvasElement }) => {
    await expect([...canvasElement.querySelectorAll('.site-chip')].map((c) => c.querySelector('.tnum') !== null)).toEqual([true, true, true, false])
  },
}
