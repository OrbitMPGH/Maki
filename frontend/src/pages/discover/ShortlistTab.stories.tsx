import { getFail, getHang, getJson } from '@sb/mocks/api'
import { discoverPage, resetTabState } from '@sb/mocks/discover'
import { changedEntry, hiatusEntry, removedEntry, shortlistEntries, shortlistMock, shortlistNoDumpHandlers } from '@sb/mocks/shortlist'
import { mswStory, bodyOf, clickBtn, expect, goneRole, goneText, noText, seeRole, seeRoles, seeText, textPlay, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { ShortlistTab } from './ShortlistTab'

const filled = shortlistMock(shortlistEntries)
const empty = shortlistMock([])
const requester = shortlistMock(shortlistEntries)
const meta = {
  component: ShortlistTab, tags: ['ai-generated'], beforeEach: () => { resetTabState(); for (const m of [filled, empty, requester]) m.reset() },
  parameters: { layout: 'padded', msw: discoverPage(...filled.handlers) },
} satisfies Meta<typeof ShortlistTab>
export default meta
type Story = StoryObj<typeof meta>
export const Filled: Story = {
  play: async ({ canvas }) => {
    await seeRoles(canvas, 'heading', 'Changed since you saved them', 'Waiting for you')
    await seeText(
      canvas, 'Completed since you saved it', '+12 chapters', 'Wait for the ending before starting.',
      'Saved 2 months ago from Trending now', /^Saved .* from Currently popular$/, '2 titles have waited more than six months.',
    )
    await expect((await canvas.findAllByText(removedEntry.title)).length).toBeGreaterThan(0)
    await seeRole(canvas, 'button', `Remove ${removedEntry.title} from your shortlist`)
    await seeText(canvas, 'Manhwa')
  },
}
export const HasAnAnime: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /^Has an anime/)
    await goneText(canvas, hiatusEntry.title)
    await seeText(canvas, changedEntry.title)
  },
}
export const InTheLibrary: Story = {
  play: async ({ canvas }) => {
    const rows = await canvas.findAllByText('In the library')
    await wf(() => expect(rows.length).toBeGreaterThanOrEqual(2))
    await expect(await canvas.findByRole('link', { name: 'Open series' })).toHaveAttribute('href', '/series/3')
  },
}
export const GotIt: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Got it' }))[0])
    await goneText(canvas, 'Completed since you saved it')
  },
}
export const ChangedFilter: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /^Changed since saved/)
    await goneRole(canvas, 'heading', 'Waiting for you')
    await seeRole(canvas, 'heading', 'Changed since you saved them')
  },
}
export const ShowTheOldest: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Show the oldest')
    await goneText(canvas, /have waited more than six months/)
  },
}
export const EditNote: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Edit note' }))[0])
    const input = await canvas.findByRole('textbox', { name: 'Note for later' })
    await wf(() => { input.focus(); expect(input).toHaveFocus() })
    await userEvent.clear(input)
    await userEvent.type(input, 'Start in spring{Enter}')
    await seeText(canvas, 'Start in spring')
  },
}
export const RemoveWithUndo: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, `Remove ${changedEntry.title} from your shortlist`)
    await goneText(canvas, changedEntry.title)
    await clickBtn(bodyOf(canvasElement), userEvent, 'Undo')
    await seeText(canvas, changedEntry.title)
  },
}
export const Empty: Story = {
  parameters: { msw: discoverPage(...empty.handlers) },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Nothing on your shortlist')
    await expect(await canvas.findByRole('button', { name: 'How the shortlist differs from your library' })).toHaveAttribute('aria-expanded', 'false')
    await seeRole(canvas, 'link', 'Browse the catalogue')
  },
}
export const EmptyDisclosureOpen: Story = {
  parameters: { msw: discoverPage(...empty.handlers) },
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'How the shortlist differs from your library'); await seeRole(canvas, 'rowheader', 'Stats, Rewind, XP') },
}
export const NoDump: Story = {
  parameters: { msw: discoverPage(...shortlistNoDumpHandlers) },
  play: async ({ canvas }) => { await seeText(canvas, "Discover's catalogue is not downloaded yet"); await noText(canvas, 'Nothing on your shortlist') },
}
export const Requester: Story = {
  parameters: {
    auth: 'reader',
    msw: discoverPage(
      getJson('/requests', [{
        id: 5, kind: 'NewSeries', status: 'Pending', userId: 2, requestedBy: 'reader', metadataProviderId: String(shortlistEntries[2].item?.providerId), seriesId: null,
        title: shortlistEntries[2].item?.title, coverUrl: null, year: null, chapterStart: null, chapterEnd: null, note: null, created: new Date().toISOString(), resolvedAt: null,
        resolvedBy: null, resolutionNote: null, queuedCount: null, editedAt: null, editedBy: null, originalChapterStart: null, originalChapterEnd: null,
      }]),
      ...requester.handlers,
    ),
  },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByRole('button', { name: 'Request' })).length).toBeGreaterThan(0)
    await seeText(canvas, 'Requested')
    await goneRole(canvas, 'button', 'Add to library')
  },
}
export const Loading = mswStory(discoverPage(getHang('/shortlist')))
export const LoadError = mswStory(discoverPage(getFail('/shortlist', 500, 'The shortlist could not be read')), textPlay('Could not load your shortlist'))
