import { http, HttpResponse } from 'msw'
import { api, getFail, getHang, getJson } from '@sb/mocks/api'
import { activityHandler, insightsFor, insightsHandler, sectionProps, standingFor, standingHandler } from '@sb/mocks/insights'
import { mswStory, expect, noText, seeText, textPlay, type Meta, type StoryObj } from '@sb/storyHelpers'
import TasteSection from './TasteSection'

const withTaste = (taste: Partial<ReturnType<typeof insightsFor>['taste']>, play: Story['play']): Story => ({
  parameters: {
    msw: [
      activityHandler(),
      http.get(api('/stats/insights'), ({ request }) => {
        const p = new URL(request.url).searchParams
        const base = insightsFor(p.get('from') ?? '2026-09-20', p.get('to') ?? '2026-10-19', 'rich')
        return HttpResponse.json({ ...base, taste: { ...base.taste, ...taste } })
      }),
      standingHandler(),
    ],
  },
  play,
})
const meta = { component: TasteSection, tags: ['ai-generated'], parameters: { layout: 'padded' }, decorators: [(Story) => <div className="stats-layout"><Story /></div>], args: sectionProps } satisfies Meta<typeof TasteSection>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = { play: textPlay('Lean', 'You vs the crowd', 'Creators you return to', 'Found Family', /You rate 0.6/) }
export const NewReader: Story = {
  parameters: {
    msw: [
      activityHandler('sparse'), insightsHandler('sparse'),
      getJson('/stats/standing', () => { const b = standingFor('sparse'); return { ...b, behaviour: { ...b.behaviour, chaptersRead: 0, readingDays: 0 } } }),
    ],
  },
  play: async ({ canvas }) => { await seeText(canvas, /Not enough reading yet to say what your taste is/); await noText(canvas, 'Lean') },
}
export const QuietWindow: Story = {
  parameters: { msw: [activityHandler('sparse'), insightsHandler('sparse'), standingHandler('sparse')] },
  play: async ({ canvas }) => { await seeText(canvas, /Nothing read in this window/); await noText(canvas, /Not enough reading yet/) },
}
export const SingleValues = withTaste(
  { types: [{ name: 'Manga', count: 84 }], demographics: [{ name: 'Shounen', count: 84 }], eras: [{ decade: 2020, chapters: 84 }] },
  async ({ canvas }) => { await seeText(canvas, /Everything you read was/); await noText(canvas, 'Type mix', 'Era') },
)
export const UnknownBuckets = withTaste(
  { types: [{ name: 'unknown', count: 84 }], demographics: [{ name: '', count: 84 }], eras: [{ decade: null, chapters: 84 }] },
  async ({ canvas }) => { await seeText(canvas, 'Type mix', 'Demographic', 'Era'); await noText(canvas, /Everything you read/) },
)
export const ReadTrackingOff = mswStory([activityHandler('untracked')], textPlay('No reading tracked yet'))
export const Loading = mswStory(['/stats/activity', '/stats/insights', '/stats/standing'].map(getHang))
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/stats/insights', 500)] },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByText("Couldn't load your reading insights"))[0]).toBeVisible()
    await expect(canvas.getAllByRole('button', { name: 'Retry' })[0]).toBeVisible()
    await expect(canvas.getByText('Tags that keep showing up')).toBeVisible()
  },
}
