import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { cover } from '../../../.storybook/mocks/api'
import { catalogueItem, popularPicks, recommendedPicks } from '../../../.storybook/mocks/home'
import { shortlistEntry, shortlistMock } from '../../../.storybook/mocks/shortlist'
import { calledTimes, calledWith, clickBtn, noRole, noText, rolePlay, seeRole, seeText, textPlay, withBox, withWidth } from '../../../.storybook/storyHelpers'
import { DiscoverRailRow, EngineCard, EngineRailRow, RecommendationCard, RecommendationRow } from './DiscoverRail'

const item = catalogueItem(1)
const owned = (id: string) => (id === popularPicks[popularPicks.length - 1].providerId ? 3 : null)
const savedCard = shortlistMock([shortlistEntry(item, { savedFrom: 'rail:trending', createdAtUtc: new Date().toISOString() })])
const hoverCard = shortlistMock([])
const withShortlist = (mock: ReturnType<typeof shortlistMock>) => ({ beforeEach: () => mock.reset(), parameters: { msw: mock.handlers } })
const listRow = (density: 'compact' | 'default' | 'comfortable', ownedId: number | null = null, extra?: Partial<Story>): Story => ({
  render: (a) => <div style={{ width: 640 }}><RecommendationRow item={a.item} inLibrarySeriesId={ownedId} density={density} onOpen={a.onOpen} /></div>, ...extra,
})
const engineStory = (pick: (typeof recommendedPicks)[number], play?: Story['play'], ownedId: number | null = null, seed?: string | null): Story => ({
  render: (a) => <EngineCard item={pick} inLibrarySeriesId={ownedId} onOpen={a.onOpen} seedCoverUrl={seed} />, ...(play && { play }),
})
const wide = (render: Story['render'], play?: Story['play']): Story => ({
  parameters: { layout: 'padded' }, decorators: [withBox({ width: '100%' })], render, ...(play && { play }),
})

const meta = {
  component: RecommendationCard, tags: ['ai-generated'],
  args: { item, inLibrarySeriesId: null, onOpen: fn() }, parameters: { layout: 'centered' }, decorators: [withWidth(200)],
} satisfies Meta<typeof RecommendationCard>

export default meta
type Story = StoryObj<typeof meta>

export const NotInLibrary: Story = {
  play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, `View and add ${item.title}`); await calledWith(args.onOpen, item) },
}
export const InLibrary: Story = { args: { inLibrarySeriesId: 3 }, play: rolePlay('button', `View ${item.title}`) }
export const WithReason: Story = { args: { reasonOverride: undefined } }
export const SequelReason: Story = { args: { item: catalogueItem(2, { relationKind: 'Sequel', relatedToTitle: 'Lanterns Over Kasumi' }) } }
export const ReasonHidden: Story = { args: { reasonOverride: null } }
export const NoRatingOrCover: Story = { args: { item: catalogueItem(3, { rating: null, thumbUrl: null, thumbUrlHiDpi: null, coverUrl: null, year: null, totalChapters: null }) } }
export const LongTitle: Story = { args: { item: catalogueItem(4, { title: 'The Extremely Long Title of a Series That Keeps Going Past Every Reasonable Limit' }) } }
export const ListRow: Story = listRow('default', null, {
  play: async ({ args, canvas, userEvent }) => {
    const open = await clickBtn(canvas, userEvent, `View and add ${item.title}`)
    await calledWith(args.onOpen, item); await expect(open.querySelector('button')).toBeNull()
    await userEvent.keyboard('{Enter}'); await calledTimes(args.onOpen, 2)
  },
})
export const Shortlisted: Story = {
  ...withShortlist(savedCard),
  play: async ({ canvas }) => {
    await seeRole(canvas, 'button', `View ${item.title}, on your shortlist`)
    await expect(await canvas.findByRole('button', { name: `Remove ${item.title} from your shortlist` })).toHaveAttribute('aria-pressed', 'true')
    await noRole(canvas, 'button', `View and add ${item.title}`)
  },
}
export const ShortlistedWhenOwned: Story = {
  args: { inLibrarySeriesId: 3 }, ...withShortlist(savedCard),
  play: async ({ canvas }) => { await seeRole(canvas, 'button', `View ${item.title}`); await noRole(canvas, 'button', /your shortlist/) },
}
export const SaveOnHover: Story = {
  args: { savedFrom: { savedFrom: 'rail:trending' } }, ...withShortlist(hoverCard),
  play: async ({ args, canvas, userEvent }) => {
    const save = await canvas.findByRole('button', { name: `Shortlist ${item.title}` })
    await userEvent.tab(); await userEvent.tab(); await expect(save).toHaveFocus()
    await waitFor(() => expect(save).toBeVisible()); await userEvent.click(save)
    await seeRole(canvas, 'button', `View ${item.title}, on your shortlist`)
    await waitFor(() => expect(hoverCard.snapshot().map((e) => e.savedFrom)).toEqual(['rail:trending']))
    await expect(args.onOpen).not.toHaveBeenCalled()
  },
}
export const ListRowShortlisted: Story = listRow('default', null, {
  ...withShortlist(savedCard),
  play: async ({ args, canvas, userEvent }) => {
    const save = await canvas.findByRole('button', { name: `Remove ${item.title} from your shortlist` })
    await expect(save).toHaveAttribute('aria-pressed', 'true'); await userEvent.click(save)
    await waitFor(() => expect(canvas.queryByRole('button', { name: `Remove ${item.title} from your shortlist` })).toBeNull())
    await expect(args.onOpen).not.toHaveBeenCalled()
  },
})
export const ListRowOwnedCompact: Story = listRow('compact', 3)
export const ListRowComfortable: Story = listRow('comfortable')
export const EngineCardWithReasons: Story = engineStory(recommendedPicks[2], async ({ canvas }) => {
  await seeText(canvas, 'Fans of'); await expect(await canvas.findByTitle(/Readers who finished .* also finished this/)).toBeVisible()
})
export const EngineCardAuthorMatch: Story = engineStory(recommendedPicks[1], textPlay('By an author you read'), 7)

const longCoRead = 'The Shy Transfer Student Keeps Leaving Notes in My Locker and I Cannot Tell Who'
const longFeel = 'I Was Engaged to the Rival Heiress Who Hates Me More Than Anyone in Class'
const seedPicks = [
  { item: catalogueItem(31, { coRead: true, coReadWithTitle: longCoRead, becauseOfTitle: null, authorMatch: false }), seed: cover('seed-coread') },
  { item: catalogueItem(32, { becauseOfTitle: longFeel }), seed: cover('seed-feel') },
  { item: catalogueItem(33, { coRead: true, coReadWithTitle: 'Lanterns Over Kasumi', becauseOfTitle: null, authorMatch: false }), seed: cover('seed-short') },
  { item: catalogueItem(34, { relationKind: 'Sequel', relatedToTitle: 'Moonlit Ledger of the Northern Archive', becauseOfTitle: null }), seed: cover('seed-sequel') },
  { item: catalogueItem(35, { authorMatch: true, becauseOfTitle: null }), seed: null },
]
const sharedSeedPicks = [40, 41, 42, 43, 44].map((n) => catalogueItem(n, { coRead: true, coReadWithTitle: 'Lanterns Over Kasumi', becauseOfTitle: null, authorMatch: false }))

export const EngineCardSeedCoverCoRead: Story = engineStory(seedPicks[0].item, async ({ canvas, canvasElement }) => {
  await seeText(canvas, 'Fans of', longCoRead); await waitFor(() => expect(canvasElement.querySelector('.engine-why-seed')).toBeVisible())
}, null, seedPicks[0].seed)
export const EngineCardSeedWithoutCover: Story = engineStory(seedPicks[1].item, async ({ canvas, canvasElement }) => {
  await seeText(canvas, 'Feels like'); await expect(canvasElement.querySelector('.engine-why-seed')).toBeNull()
})
export const EngineCardReasonShapes: Story = wide(
  (a) => (
    <div style={{ display: 'grid', gap: 24 }}>
      {[true, false].map((withSeed) => (
        <section key={String(withSeed)}>
          <h3 style={{ margin: '0 0 8px' }}>{withSeed ? 'With seed cover' : 'Without seed cover'}</h3>
          <div style={{ display: 'flex', gap: 12 }}>
            {seedPicks.map(({ item: pick, seed }) => (
              <div key={pick.providerId} style={{ width: 226, flex: 'none' }}><EngineCard item={pick} inLibrarySeriesId={null} onOpen={a.onOpen} seedCoverUrl={withSeed ? seed : null} /></div>
            ))}
          </div>
        </section>
      ))}
    </div>
  ),
  async ({ canvas, canvasElement }) => { await seeRole(canvas, 'heading', 'With seed cover'); await waitFor(() => expect(canvasElement.querySelectorAll('.engine-why-seed').length).toBe(4)) },
)
export const RailOfCatalogueCards: Story = wide(
  (a) => <DiscoverRailRow items={popularPicks} seriesIdFor={(i) => owned(i.providerId)} onOpen={a.onOpen} />,
  async ({ args, canvas, userEvent }) => {
    await seeRole(canvas, 'button', /View Iron Petal Academy/)
    await clickBtn(canvas, userEvent, /View and add Hollow Orchard Postman/)
    await expect(args.onOpen).toHaveBeenCalledOnce()
  },
)
export const RailWithReasons: Story = wide((a) => <DiscoverRailRow items={recommendedPicks} seriesIdFor={() => null} onOpen={a.onOpen} showReason />)
export const EngineRail: Story = wide(
  (a) => <EngineRailRow items={recommendedPicks} seriesIdFor={() => null} onOpen={a.onOpen} />,
  async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelectorAll('.engine-why-seed').length).toBe(2)) },
)
export const EngineRailSharedReason: Story = wide(
  (a) => <EngineRailRow items={sharedSeedPicks} seriesIdFor={() => null} onOpen={a.onOpen} />,
  async ({ canvas, canvasElement }) => {
    await seeText(canvas, 'Readers who finished Lanterns Over Kasumi also finished these'); await noText(canvas, 'Fans of')
    await waitFor(() => expect(canvasElement.querySelectorAll('.engine-why-chips .tag-chip').length).toBeGreaterThan(0))
  },
)
