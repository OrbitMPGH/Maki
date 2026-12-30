import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { continueReading } from '../../../.storybook/mocks/home'
import { paletteSeries } from '../../../.storybook/mocks/shell/series'
import type { HomeReadingItem, RecommendationItem } from '../../api/hooks'
import type { NumberedChapter } from './chapterByNumber'
import { ALL_ITEMS } from '../../nav'
import { useThemeChoice } from '../../theme-context'
import CommandPalette from './CommandPalette'

const INPUT_NAME = 'Read, find or do anything'

const reading: HomeReadingItem[] = paletteSeries.filter((s) => s.displayTitle !== 'Paper Moon Detective').slice(0, 5).map((s, i) => ({
  ...continueReading[0],
  seriesId: s.id,
  seriesTitle: s.displayTitle,
  coverUrl: s.coverUrl,
  chapterId: 900 + s.id,
  chapterLabel: `Ch.${40 + i}`,
  page: i === 0 ? 4 : 0,
  pageCount: i === 0 ? 18 : 0,
  unreadChapters: 11,
  arrivedAt: i === 1 ? new Date().toISOString() : null,
}))
const chapter: NumberedChapter = {
  chapterId: 812, label: 'Ch.12', onDisk: true, read: false, page: 0, pageCount: 0, unreadUpTo: [810, 811, 812],
}

const base = [
  http.get(api('/series'), () => HttpResponse.json(paletteSeries)),
  http.get(api('/home/reading'), () => HttpResponse.json({ continueReading: reading })),
  http.get(api('/reader/series/:id/continue'), () => new HttpResponse(null, { status: 204 })),
  http.get(api('/reader/series/:id/chapter'), () => HttpResponse.json(chapter)),
]

const meta = {
  component: CommandPalette,
  tags: ['ai-generated'],
  args: { navItems: ALL_ITEMS },
  parameters: {
    layout: 'centered',
    msw: base,
  },
} satisfies Meta<typeof CommandPalette>

export default meta
type Story = StoryObj<typeof meta>

export const Closed: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Search/ })).toBeVisible()
    await expect(await canvas.findByText('Search')).toBeVisible()
  },
}

export const Opened: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole('combobox', { name: INPUT_NAME })
    await waitFor(() => expect(input).toHaveFocus())
    // The covers first, the first of them chosen, and every page below, Notifications included.
    const first = await body.findByRole('option', { name: 'Lanterns Over Kasumi, Ch. 40, page 5 of 18' })
    await waitFor(() => expect(first).toHaveAttribute('aria-selected', 'true'))
    await expect(body.getByRole('option', { name: 'The Ninth Kitchen, Ch. 41, new today' })).toBeVisible()
    await expect(body.getByRole('option', { name: 'Library' })).toBeInTheDocument()
    await expect(body.getByRole('option', { name: 'Notifications' })).toBeInTheDocument()
    await expect(input).toHaveAttribute('aria-activedescendant', first.id)
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(first).toHaveAttribute('aria-selected', 'false'))
  },
}

export const OpenedWithShortcut: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await userEvent.keyboard('{Control>}k{/Control}')
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByRole('combobox', { name: INPUT_NAME })).toBeVisible())
  },
}

/** The shortcut still opens the palette while the cursor sits in a text field elsewhere on the page. */
export const OpenedWithShortcutFromField: Story = {
  decorators: [
    (Story) => (
      <>
        <input aria-label="Filter library" />
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('textbox', { name: 'Filter library' }))
    await userEvent.keyboard('{Control>}k{/Control}')
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByRole('combobox', { name: INPUT_NAME })).toBeVisible())
  },
}

export const SearchSeries: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'moon')
    await waitFor(async () => expect(await body.findByRole('option', { name: /Paper Moon Detective/ })).toBeVisible())
    // Everything is read, so its first button opens it. The last row hands the text to Add series.
    await expect(await body.findByRole('option', { name: 'Open series, Paper Moon Detective, 61 chapters, all read' })).toBeVisible()
    await expect(await body.findByRole('option', { name: /Search for “moon”/ })).toBeVisible()
  },
}

/** A match through another title shows that title under the shown one, with the match marked. */
export const SearchByOtherTitle: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), '紙の月')
    const row = await body.findByRole('group', { name: 'Paper Moon Detective' })
    await expect(await within(row).findByText('紙の月')).toHaveProperty('tagName', 'MARK')
    await expect(row).toHaveTextContent('紙の月探偵')
  },
}

export const SearchSetting: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'text size')
    // A setting with exactly that name comes first.
    await waitFor(() => expect(body.getAllByRole('option')[0]).toHaveTextContent(/Text size.*Settings, /))
  },
}

export const ArrowKeysMoveSelection: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole('combobox', { name: INPUT_NAME })
    await userEvent.type(input, 'a')
    await waitFor(() => expect(body.getAllByRole('option')[0]).toHaveAttribute('aria-selected', 'true'))
    await userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(body.getAllByRole('option')[0]).toHaveAttribute('aria-selected', 'false'))
    await userEvent.keyboard('{ArrowUp}{ArrowUp}')
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveAttribute('aria-selected', 'true'))
  },
}

export const NoSeriesMatch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'zzzqx')
    // A title that is not in the library still gets a way into the Add page.
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent(/for “zzzqx”.*Add series/))
  },
}

export const ReaderSeesRequest: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'zzzqx')
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent('Request series'))
  },
}

export const LibraryStillLoading: Story = {
  args: { navItems: [] },
  parameters: { msw: [http.get(api('/series'), () => neverResolve()), ...base] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'zzzqx')
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[aria-busy]')).not.toBeNull())
    await expect(body.queryByText('No matches')).toBeNull()
  },
}

export const LibraryFailed: Story = {
  parameters: { msw: [http.get(api('/series'), () => failWith(500)), ...base] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'lantern')
    await expect(await body.findByText("Couldn't search your library")).toBeVisible()
    await expect(body.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(body.queryByText('No matches')).toBeNull()
  },
}

// Notifications has no sidebar item, so it is listed even when the caller passes no pages.
export const NotificationsWithoutNavItems: Story = {
  args: { navItems: [] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('option', { name: 'Notifications' })).toBeInTheDocument()
  },
}

/** A plain letter bound to search types into a field instead, and Enter bound to it still presses a focused button. */
export const ReboundKeysLeaveTypingAndButtonsAlone: Story = {
  parameters: {
    msw: [
      ...base,
      http.get(api('/settings/shortcuts'), () => HttpResponse.json({ bindings: { 'app.search': ['j', 'Enter'] } })),
    ],
  },
  decorators: [
    (Story) => (
      <>
        <input aria-label="Filter library" />
        <button type="button" onClick={(event) => (event.currentTarget.textContent = 'Pressed')}>
          Press me
        </button>
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Search/ })).toHaveTextContent('J'))
    await userEvent.click(canvas.getByRole('textbox', { name: 'Filter library' }))
    await userEvent.keyboard('jo')
    await expect(canvas.getByRole('textbox', { name: 'Filter library' })).toHaveValue('jo')
    canvas.getByRole('button', { name: 'Press me' }).focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Pressed' })).toBeVisible())
    await expect(body.queryByRole('combobox', { name: INPUT_NAME })).toBeNull()
  },
}

/** Keys pressed right after the last letter pick from the results for that text, even when those are not drawn yet. */
export const FastKeysPickFromTheNewResults: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole<HTMLInputElement>('combobox', { name: INPUT_NAME })
    await body.findByRole('option', { name: 'Notifications' })
    // All in one task, so that nothing can render in between.
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'moon')
    input.dispatchEvent(new InputEvent('input', { bubbles: true }))
    for (const key of ['ArrowDown', 'ArrowUp', 'ArrowUp']) input.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }))
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent('Search for “moon”'))
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveAttribute('aria-selected', 'true'))
  },
}

/** Enter pressed for a text that is gone before its results came picks nothing. */
export const ChangedTextDropsEarlyKeys: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole<HTMLInputElement>('combobox', { name: INPUT_NAME })
    await body.findByRole('option', { name: 'Notifications' })
    const type = (text: string) => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, text)
      input.dispatchEvent(new InputEvent('input', { bubbles: true }))
    }
    type('moon')
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))
    type('moo')
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent('Search for “moo”'))
    await expect(input).toBeVisible()
  },
}

/** Once there is text, a clear button empties the field and hands focus back to it. */
export const ClearsTheQuery: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole('combobox', { name: INPUT_NAME })
    await expect(body.queryByRole('button', { name: 'Clear search' })).toBeNull()
    await userEvent.type(input, 'moon')
    await userEvent.click(await body.findByRole('button', { name: 'Clear search' }))
    await waitFor(() => expect(input).toHaveValue(''))
    await waitFor(() => expect(input).toHaveFocus())
    await body.findByRole('option', { name: 'Notifications' })
  },
}

type Canvas = Parameters<NonNullable<Story['play']>>[0]

async function openWith({ canvas, canvasElement, userEvent }: Canvas, text: string) {
  await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
  const body = within(canvasElement.ownerDocument.body)
  await body.findByRole('option', { name: 'Notifications' })
  const input = await body.findByRole<HTMLInputElement>('combobox', { name: INPUT_NAME })
  await userEvent.type(input, text)
  return { body, input }
}

/** The best series has its buttons as options of its own: Tab goes from one to the next, the focus stays in the field. */
export const BestSeriesButtons: Story = {
  play: async (context) => {
    const { body, input } = await openWith(context, 'lantern')
    const read = await body.findByRole('option', { name: 'Read Ch. 40, Lanterns Over Kasumi, Ch. 40, page 5 of 18' })
    await waitFor(() => expect(input).toHaveAttribute('aria-activedescendant', read.id))
    await context.userEvent.keyboard('{Tab}')
    const open = body.getByRole('option', { name: 'Open series' })
    await waitFor(() => expect(input).toHaveAttribute('aria-activedescendant', open.id))
    await expect(input).toHaveFocus()
    await context.userEvent.keyboard('{Shift>}{Tab}{/Shift}')
    await waitFor(() => expect(input).toHaveAttribute('aria-activedescendant', read.id))
  },
}

export const ReadsAChapterByNumber: Story = {
  play: async (context) => {
    const { body } = await openWith(context, 'ashen 12')
    // A link once the chapter is known, a button until then.
    const row = await waitFor(() => {
      const found = body.getByRole('option', { name: /Read Ch\. 12/ })
      expect(found).toHaveAttribute('href', '/read/812')
      return found
    })
    await expect(row).toHaveAttribute('aria-selected', 'true')
    await expect(row).toHaveTextContent('Ashen Crown Regression')
  },
}

export const OffersToDownloadAMissingChapter: Story = {
  parameters: {
    msw: [
      http.get(api('/reader/series/:id/chapter'), () => HttpResponse.json({ ...chapter, onDisk: false })),
      ...base,
    ],
  },
  play: async (context) => {
    const { body } = await openWith(context, 'ashen 12')
    await expect(await body.findByRole('option', { name: "Ch. 12 isn't on disk, Download" })).toBeVisible()
  },
}

export const MarksReadOnlyWithANumber: Story = {
  play: async (context) => {
    const { body, input } = await openWith(context, 'ashen read to 12')
    const row = await body.findByRole('option', { name: /Mark read up to Ch\. 12/ })
    await waitFor(() => expect(row).toHaveTextContent('Ashen Crown Regression, marks 3 chapters'))
    await context.userEvent.clear(input)
    await context.userEvent.type(input, 'ashen')
    await waitFor(() => expect(body.queryByRole('option', { name: /Mark read/ })).toBeNull())
  },
}

/** The three ways to pause stand in the row. A failure keeps the window open and says why. */
export const PausesDownloads: Story = {
  parameters: { msw: [http.put(api('/queue/pause'), () => failWith(500, 'The queue is busy')), ...base] },
  play: async (context) => {
    const { body, input } = await openWith(context, 'pause')
    const manual = await body.findByRole('option', { name: 'Pause downloads, Until I resume' })
    await waitFor(() => expect(manual).toHaveAttribute('aria-selected', 'true'))
    await context.userEvent.keyboard('{Tab}{Enter}')
    await expect(await body.findByRole('alert')).toHaveTextContent('The queue is busy')
    await expect(input).toBeVisible()
  },
}

export const ReaderMayNotPause: Story = {
  parameters: { auth: 'reader' },
  play: async (context) => {
    const { body } = await openWith(context, 'pause')
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent('for “pause”'))
    await expect(body.queryByRole('option', { name: /Pause downloads/ })).toBeNull()
  },
}

function Ground() {
  return <output aria-label="Ground">{useThemeChoice().background}</output>
}

/** Backgrounds show while you move over them. Escape goes back a step and puts the old one back. */
export const BackgroundStep: Story = {
  decorators: [(Story) => <><Ground /><Story /></>],
  play: async (context) => {
    const { body, input } = await openWith(context, 'dark')
    const ground = context.canvas.getByLabelText('Ground')
    const before = ground.textContent
    await waitFor(() => expect(body.getAllByRole('option')[0]).toHaveTextContent('Background'))
    await context.userEvent.keyboard('{Enter}')
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(9))
    await context.userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(ground).not.toHaveTextContent(before!))
    await context.userEvent.keyboard('{Escape}')
    await waitFor(() => expect(ground).toHaveTextContent(before!))
    await expect(input).toHaveValue('dark')
  },
}

export const RateStep: Story = {
  play: async (context) => {
    const { body, input } = await openWith(context, 'rate ashen')
    await waitFor(() => expect(body.getAllByRole('option')[0]).toHaveTextContent('Rate Ashen Crown Regression'))
    await context.userEvent.keyboard('{Enter}')
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(10))
    await context.userEvent.keyboard('{Backspace}')
    await waitFor(() => expect(input).toHaveValue('rate ashen'))
  },
}

const answer = (providerId: string, title: string): RecommendationItem =>
  ({
    providerId, title, coverUrl: null, thumbUrl: null, thumbUrlHiDpi: null, description: null, year: 2019, status: 'releasing',
    rating: null, totalChapters: 64, type: 'manga', matchedGenres: [], matchedTags: [], authorMatch: false,
  }) as unknown as RecommendationItem

/** What the library lacks is asked of the catalogue. Its first answer takes the place of the row that waited for it. */
export const CatalogueAnswers: Story = {
  parameters: {
    msw: [
      http.post(api('/recommendations/discover/search'), () =>
        HttpResponse.json({ items: [answer('9001', 'Pandora Hearts'), answer('9002', 'Pandora in the Crimson Shell')], total: 2 })),
      ...base,
    ],
  },
  play: async (context) => {
    const { body } = await openWith(context, 'pandora')
    const first = await body.findByRole('option', { name: /Pandora Hearts/ })
    await expect(first).toHaveTextContent(/Manga.*2019.*64 chapters/)
    await waitFor(() => expect(first).toHaveAttribute('aria-selected', 'true'))
    await expect(body.getByRole('option', { name: /See all results for “pandora”/ })).toBeInTheDocument()
  },
}

/** Nothing is called "pandora 12", so the catalogue is asked for "pandora". */
export const CatalogueWithoutTheNumber: Story = {
  parameters: {
    msw: [
      http.post(api('/recommendations/discover/search'), async ({ request }) => {
        const { query } = (await request.json()) as { query: string }
        const items = query === 'pandora' ? [{ ...answer('9001', 'Pandora Hearts'), totalChapters: undefined }] : []
        return HttpResponse.json({ items, total: items.length })
      }),
      ...base,
    ],
  },
  play: async (context) => {
    const { body } = await openWith(context, 'pandora 12')
    const first = await body.findByRole('option', { name: /Pandora Hearts/ })
    await expect(first).not.toHaveTextContent('chapters')
    await expect(body.getByRole('option', { name: /See all results for “pandora”/ })).toBeInTheDocument()
  },
}
