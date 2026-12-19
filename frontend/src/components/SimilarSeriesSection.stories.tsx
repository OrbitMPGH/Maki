import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, getFail, getJson } from '../../.storybook/mocks/api'
import { similarItems } from '../../.storybook/mocks/series/fixtures'
import { seriesMsw } from '../../.storybook/mocks/series'
import { uiSettings } from '../../.storybook/mocks/shared'
import { noRole, noText, rolePlay, seeRole } from '../../.storybook/storyHelpers'
import { SimilarSeriesSection } from './SimilarSeriesSection'

const noHeading: Story['play'] = async ({ canvas }) => { await noRole(canvas, 'heading', 'More like this') }
const meta = { component: SimilarSeriesSection, tags: ['ai-generated'], args: { seriesId: 1 }, parameters: { layout: 'padded', msw: seriesMsw() } } satisfies Meta<typeof SimilarSeriesSection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: rolePlay('heading', 'More like this') }
export const SkipsWhatRelatedShows: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/related'), ({ params }) => HttpResponse.json(similarItems(Number(params.id)).slice(0, 1)))) },
  play: async ({ canvas }) => {
    const [first, second] = similarItems(1)
    await seeRole(canvas, 'heading', 'More like this')
    await expect(await canvas.findAllByText(second.title)).not.toHaveLength(0)
    await noText(canvas, first.title)
  },
}
export const WaitsForRelated: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/related'), async ({ params }) => { await delay(800); return HttpResponse.json(similarItems(Number(params.id)).slice(0, 1)) })) },
  play: async ({ canvas }) => {
    await new Promise((r) => setTimeout(r, 400))
    await noRole(canvas, 'heading', 'More like this')
    await expect(await canvas.findByRole('heading', { name: 'More like this' }, { timeout: 3000 })).toBeVisible()
    await noText(canvas, similarItems(1)[0].title)
  },
}
export const NothingSimilar: Story = { parameters: { msw: seriesMsw(getJson('/series/:id/similar', [])) }, play: noHeading }
export const HiddenInSettings: Story = {
  parameters: { msw: seriesMsw(getJson('/settings/ui', { ...uiSettings, seriesSections: { related: true, similar: false } })) },
  play: noHeading,
}
export const RequestFails: Story = { parameters: { msw: seriesMsw(getFail('/series/:id/similar', 500)) } }
