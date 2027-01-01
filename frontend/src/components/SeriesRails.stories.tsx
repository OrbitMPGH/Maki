import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { Stack } from '@mantine/core'
import { api } from '../../.storybook/mocks/api'
import { sideStoriesFor } from '../../.storybook/mocks/series/fixtures'
import { seriesMsw } from '../../.storybook/mocks/series'
import { SeriesRails } from './SeriesRails'

const sideStories = http.get(api('/series/:id/story'), ({ params }) => HttpResponse.json(sideStoriesFor(Number(params.id))))

const meta = {
  component: SeriesRails,
  tags: ['ai-generated'],
  args: { seriesId: 1 },
  parameters: { layout: 'padded', msw: seriesMsw(sideStories) },
  decorators: [
    (Story) => (
      <Stack>
        <Story />
      </Stack>
    ),
  ],
} satisfies Meta<typeof SeriesRails>

export default meta
type Story = StoryObj<typeof meta>

const tops = async (canvas: ReturnType<typeof within>, first: string) => {
  const a = await canvas.findByRole('heading', { name: first })
  const b = await canvas.findByRole('heading', { name: 'More like this' })
  return [a.getBoundingClientRect().top, b.getBoundingClientRect().top]
}

/** Two side stories beside the titles that feel alike. */
export const SharesARow: Story = {
  play: async ({ canvas, canvasElement }) => {
    const [related, similar] = await tops(canvas, 'Related series')
    await expect(Math.abs(related - similar)).toBeLessThan(2)
    await expect(canvasElement.querySelectorAll('.wide-cards > .wide-card')).toHaveLength(2)
  },
}

/** A whole story in its order keeps a row of its own. */
export const WholeStory: Story = {
  parameters: { msw: seriesMsw() },
  play: async ({ canvas }) => {
    const [story, similar] = await tops(canvas, 'The whole story')
    await expect(similar).toBeGreaterThan(story + 100)
  },
}
