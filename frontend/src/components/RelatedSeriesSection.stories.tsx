import { getFail, getJson } from '@sb/mocks/api'
import { seriesMsw } from '@sb/mocks/series'
import { uiSettings } from '@sb/mocks/shared'
import { mswStory, expect, noRole, seeRole, seeText, type Meta, type StoryObj } from '@sb/storyHelpers'
import { RelatedSeriesSection } from './RelatedSeriesSection'

const meta = { component: RelatedSeriesSection, tags: ['ai-generated'], args: { seriesId: 1 }, parameters: { layout: 'padded', msw: seriesMsw() } } satisfies Meta<typeof RelatedSeriesSection>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = { play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Related series'); await seeText(canvas, 'Sequel', 'Spin-off', 'Side story') } }
export const NothingRelated: Story = {
  parameters: { msw: seriesMsw(getJson('/series/:id/related', [])) }, play: async ({ canvasElement }) => { await expect(canvasElement.querySelector('h2, h3')).toBeNull() },
}
export const HiddenInSettings: Story = {
  parameters: { msw: seriesMsw(getJson('/settings/ui', { ...uiSettings, seriesSections: { related: false, similar: true } })) },
  play: async ({ canvas }) => { await noRole(canvas, 'heading', 'Related series') },
}
export const RequestFails = mswStory(seriesMsw(getFail('/series/:id/related')))
