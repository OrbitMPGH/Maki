import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { sideStoriesFor, storyFor } from '../../.storybook/mocks/series/fixtures'
import { seriesMsw } from '../../.storybook/mocks/series'
import { uiSettings } from '../../.storybook/mocks/shared'
import type { SeriesStory } from '../api/seriesStory'
import { RelatedSeriesSection } from './RelatedSeriesSection'

const storyIs = (story: (id: number) => SeriesStory) =>
  http.get(api('/series/:id/story'), ({ params }) => HttpResponse.json(story(Number(params.id))))

const meta = {
  component: RelatedSeriesSection,
  tags: ['ai-generated'],
  args: { seriesId: 1 },
  parameters: { layout: 'padded', msw: seriesMsw() },
} satisfies Meta<typeof RelatedSeriesSection>

export default meta
type Story = StoryObj<typeof meta>

/** Reading order, with this series in its place: owned works lead to their page, others can be added. */
export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('heading', { name: 'The whole story' })).toBeVisible()
    const cards = canvas.getAllByRole('listitem')
    await expect(cards.map((card) => card.querySelector('.wide-card-head span')?.textContent)).toEqual([
      'Prequel',
      'Main story',
      'Sequel',
      'Side story',
      'Spin-off',
    ])
    await expect(within(cards[0]).getByRole('link')).toHaveAttribute('href', '/series/2')
    await expect(within(cards[0]).getByText('Read 12 of 48')).toBeVisible()
    await expect(within(cards[1]).getByText('You are here')).toBeVisible()
    await expect(within(cards[1]).queryByRole('link')).toBeNull()
    await expect(canvasElement.querySelectorAll('[aria-current]')).toHaveLength(1)
    await expect(within(cards[2]).getByRole('button', { name: /^Add / })).toBeEnabled()
    // What can be added says how it is rated and whether it is finished.
    await expect(cards[2].querySelector('.wide-card-facts .score-inline')).toBeVisible()
    await expect(within(cards[2]).getByRole('img', { name: /completed|ongoing|hiatus|cancelled/i })).toBeVisible()
  },
}

/** Side stories and spin-offs alone have no order, so this series is not among them. */
export const SideStoriesOnly: Story = {
  parameters: { msw: seriesMsw(storyIs(sideStoriesFor)) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Related series' })).toBeVisible()
    await expect(canvas.getAllByRole('listitem')).toHaveLength(2)
    await expect(canvas.queryByText('You are here')).toBeNull()
  },
}

/** Far down a long story the rail starts at the series you are on. */
export const StartsAtThisSeries: Story = {
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 700 }}>
        <Story />
      </div>
    ),
  ],
  parameters: {
    msw: seriesMsw(
      storyIs((id) => {
        const [, here, sequel, ...rest] = storyFor(id).items
        const before = [sequel, ...rest].map((item) => ({ ...item, relation: 'Prequel' as const }))
        return { whole: true, items: [...before, here].map((item, i) => ({ ...item, order: i + 1 })) }
      }),
    ),
  },
  play: async ({ canvas }) => {
    const here = (await canvas.findByText('You are here')).closest<HTMLElement>('.wide-card')!
    const rail = here.closest<HTMLElement>('.discover-rail')!
    await waitFor(() => expect(rail.scrollLeft).toBeGreaterThan(0))
    await expect(here.getBoundingClientRect().right).toBeLessThanOrEqual(rail.getBoundingClientRect().right + 1)
  },
}

const added = fn()

/** Add opens the details, where the folder and the rest are chosen, and adds nothing by itself. */
export const AddOpensTheDetails: Story = {
  parameters: { msw: seriesMsw(http.post(api('/series'), () => (added(), failWith(500)))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    added.mockClear()
    const [, , sequel] = await canvas.findAllByRole('listitem')
    await userEvent.click(within(sequel).getByRole('button', { name: /^Add / }))
    await expect(await within(canvasElement.ownerDocument.body).findByRole('dialog')).toBeVisible()
    await expect(added).not.toHaveBeenCalled()
  },
}

/** Without the right to add, the button asks for it instead. */
export const ReaderRequests: Story = {
  parameters: { auth: 'reader', msw: seriesMsw() },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'The whole story' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Add / })).toBeNull()
    await userEvent.click(canvas.getAllByRole('button', { name: /^Request / })[0])
    await expect(await within(canvasElement.ownerDocument.body).findByRole('dialog')).toBeVisible()
  },
}

export const NothingRelated: Story = {
  parameters: { msw: seriesMsw(storyIs(() => ({ whole: false, items: [] }))) },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector('h2, h3')).toBeNull()
  },
}

export const HiddenInSettings: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/settings/ui'), () => HttpResponse.json({ ...uiSettings, seriesSections: { related: false, similar: true } })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('heading', { name: 'The whole story' })).toBeNull()
  },
}

export const RequestFails: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/story'), () => failWith(500))) },
}
