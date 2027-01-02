import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, hoursAgo, neverResolve } from '../../.storybook/mocks/api'
import { directReleases, mappingsFor, seriesMsw, sourceOrderFor, sourceRemoval } from '../../.storybook/mocks/series'
import { settingsHandlers } from '../../.storybook/mocks/settings'
import type { ScoutSnapshot, SourceOrderDto } from '../api/upgrades'
import { SourceMappingsSection } from './SourceMappingsSection'

const withOrder = (patch: Partial<SourceOrderDto>) =>
  seriesMsw(http.get(api('/sourcemapping/quality'), () => HttpResponse.json({ ...sourceOrderFor(1), ...patch })))

const finishedScout: ScoutSnapshot = {
  running: false,
  probes: 6,
  done: 6,
  measured: 6,
  startedAtUtc: hoursAgo(2),
  finishedAtUtc: hoursAgo(1),
  chapters: ['Ch. 12', 'Ch. 60', 'Ch. 131'],
  sources: [
    { mappingId: 11, state: 'done', planned: 3, done: 3, measured: 3, problem: null },
    { mappingId: 12, state: 'done', planned: 3, done: 3, measured: 3, problem: null },
  ],
}

const meta = {
  component: SourceMappingsSection,
  tags: ['ai-generated'],
  args: { seriesId: 1, seriesTitle: 'Lanterns Over Kasumi' },
  parameters: { layout: 'padded', msw: seriesMsw() },
} satisfies Meta<typeof SourceMappingsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Linked: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('MangaDex')).toBeVisible()
    await expect(await canvas.findByText('Comick')).toBeVisible()
  },
}

/** On a phone a source is one row: its kind and last chapter under the name, a switch, and a menu with the rest. */
export const Narrow: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Comick')).toBeVisible()
    await expect(await canvas.findByText('Error')).toBeVisible()
    await expect((await canvas.findAllByText(/^to ch\. /))[0]).toBeVisible()
    // Stacked rows: the switch and the row menu sit inside the screen, with nothing to scroll to.
    const controls = [
      ...(await canvas.findAllByRole('switch', { name: / enabled$/ })),
      ...canvas.getAllByRole('button', { name: /^Actions for / }),
    ]
    for (const control of controls) await expect(control.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await userEvent.click(canvas.getByRole('button', { name: 'Actions for MangaDex' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Move down' })).toBeVisible()
    await userEvent.click(body.getByRole('menuitem', { name: 'Remove mapping' }))
    await expect(await body.findByRole('dialog', { name: 'Remove MangaDex?' })).toBeVisible()
  },
}

/** The inherited order puts Madokami's digital chapters first, and the menu says so. */
export const DefaultOrderWithMadokami: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping'), () =>
        HttpResponse.json(mappingsFor(1).map((m) => (m.id === 12 ? { ...m, sourceName: 'madokami' } : m))),
      ),
    ),
  },
  play: async ({ canvas, canvasElement }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Download order/ }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(body.getByText(/^Follows the order set in Settings, but Madokami's/)).toBeVisible())
  },
}

const withVolumes = seriesMsw(
  http.get(api('/sourcemapping'), () =>
    HttpResponse.json(mappingsFor(1).map((m) => (m.id === 12 ? { ...m, sourceName: 'madokami', lastError: null } : m))),
  ),
  http.get(api('/release/direct'), () => HttpResponse.json(directReleases)),
)

/** Madokami hosts whole volumes: the row says which, and its details list them to grab or block. */
export const WithVolumes: Story = {
  parameters: { msw: withVolumes },
  play: async ({ canvas, canvasElement }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Vol. 1-8' }))
    await expect(await canvas.findByText('Vol. 3 · Ch. 17-24')).toBeVisible()
    await expect(canvas.getByText('Ch. 1-24 · 1 of 8 in your library')).toBeVisible()
    await expect(canvas.getByText(/chapters unknown$/)).toBeVisible()
    await expect(canvas.getByText('In your library')).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Grab .* v02 / })).toBeDisabled()
    await userEvent.click(canvas.getByRole('button', { name: /^Grab .* v03 .*1r0n/ }))
    await expect(await within(canvasElement.ownerDocument.body).findByText(/^Added to the queue: /)).toBeVisible()
  },
}

export const WithVolumesNarrow: Story = {
  parameters: { msw: withVolumes, viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Vol. 1-8' }))
    for (const grab of await canvas.findAllByRole('button', { name: /^(Grab|Block|Unblock) / })) {
      await expect(grab.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    }
  },
}

export const NoSourcesLinked: Story = {
  parameters: { msw: seriesMsw(http.get(api('/sourcemapping'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/No sources linked/)).toBeVisible()
  },
}

const nearMisses = [
  {
    id: 1,
    sourceName: 'weebcentral',
    sourceSeriesId: 'kasumi-lanterns',
    title: 'Kasumi no Chochin',
    url: 'https://weebcentral.example/series/kasumi-lanterns',
    coverUrl: null,
    author: 'Aoi Hoshino',
    language: 'en',
    description: 'A lantern keeper in a mountain village guards the lights that guide the dead home.',
    score: 0.52,
  },
]

export const NearMissSuggestion: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping'), () => HttpResponse.json(mappingsFor(1).slice(0, 1))),
      http.get(api('/sourcemapping/nearmisses'), () => HttpResponse.json(nearMisses)),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Is this it?')).toBeVisible()
    await expect(await canvas.findByText('Kasumi no Chochin')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /^Link Kasumi no Chochin/ })).toBeVisible()
  },
}

export const NearMissWithNothingLinked: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping'), () => HttpResponse.json([])),
      http.get(api('/sourcemapping/nearmisses'), () => HttpResponse.json(nearMisses)),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Is this it?')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /^Dismiss Kasumi no Chochin/ })).toBeVisible()
  },
}

export const MatchingInBackground: Story = {
  args: { matching: true },
  parameters: { msw: seriesMsw(http.get(api('/sourcemapping'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Searching sources for a match|Matching the remaining sources/)).toBeVisible()
  },
}

const reordered = fn()

const sourceRows = (canvasElement: HTMLElement) =>
  [...canvasElement.querySelectorAll('.sources-table tbody tr td:nth-child(2)')].map((td) => td.textContent ?? '')

export const ManualPriorityOrder: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping'), () =>
        HttpResponse.json(mappingsFor(1).map((m) => ({ ...m, priority: m.id === 11 ? 2 : m.id === 12 ? 1 : 3 }))),
      ),
      http.get(api('/sourcemapping/quality'), () => HttpResponse.json({ ...sourceOrderFor(1), order: [12, 11, 13] })),
      http.put(api('/sourcemapping/priority'), async ({ request }) => {
        reordered(await request.json())
        return HttpResponse.json([])
      }),
    ),
  },
  beforeEach: () => {
    reordered.mockClear()
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Order')).toBeVisible()
    await waitFor(() => expect(sourceRows(canvasElement).slice(0, 2).map((s) => s.slice(0, 6))).toEqual(['Comick', 'MangaD']))
    await userEvent.click(await canvas.findByRole('button', { name: 'Move Comick down' }))
    await waitFor(() => expect(reordered).toHaveBeenCalledWith({ seriesId: 1, orderedMappingIds: [11, 12, 13] }))
  },
}

export const BestQualityOrder: Story = {
  parameters: { msw: withOrder({ seriesMode: 'quality', mode: 'quality', order: [12, 11, 13], qualityOrder: [12, 11] }) },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Order')).toBeVisible()
    await waitFor(() => expect(sourceRows(canvasElement).slice(0, 2).map((s) => s.slice(0, 6))).toEqual(['Comick', 'MangaD']))
    await expect(canvas.queryByRole('spinbutton')).toBeNull()
  },
}

export const DemotedSourcesTriedLast: Story = {
  parameters: {
    msw: withOrder({ seriesMode: 'quality', mode: 'quality', demoted: { 11: 'truncated', 12: 'unreliable' } }),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Tried last')).toHaveLength(2))
  },
}

export const MeasurementRunning: Story = {
  parameters: {
    msw: withOrder({
      scout: {
        ...finishedScout,
        running: true,
        done: 2,
        measured: 2,
        finishedAtUtc: null,
        sources: [
          { mappingId: 11, state: 'measuring', planned: 3, done: 2, measured: 2, problem: null },
          { mappingId: 12, state: 'waiting', planned: 3, done: 0, measured: 0, problem: null },
        ],
      },
    }),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByText(/Measuring/)).length).toBeGreaterThan(0))
  },
}

export const MeasurementFinishedSuggestsReorder: Story = {
  parameters: {
    msw: withOrder({ scout: finishedScout, order: [12, 11, 13], qualityOrder: [11, 12] }),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Use best quality first' })).toBeVisible()
  },
}

export const MeasurementFailed: Story = {
  parameters: {
    msw: withOrder({
      scout: {
        ...finishedScout,
        measured: 0,
        sources: [
          { mappingId: 11, state: 'failed', planned: 3, done: 3, measured: 0, problem: 'failed' },
          { mappingId: 12, state: 'failed', planned: 3, done: 3, measured: 0, problem: 'cooldown' },
        ],
      },
    }),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Nothing could be measured/)).toBeVisible()
  },
}

export const SourceSwitchedOffGlobally: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping'), () =>
        HttpResponse.json([{ ...mappingsFor(1)[0], sourceName: 'shonenplaza' }, ...mappingsFor(1).slice(1)]),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Source off')).toBeVisible()
  },
}

const openRemoval = async ({ canvas, canvasElement, userEvent }: Parameters<NonNullable<Story['play']>>[0]) => {
  await userEvent.click(await canvas.findByRole('button', { name: 'Remove mapping for MangaDex' }))
  return within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Remove MangaDex?' }))
}

export const RemoveAsksForCleanup: Story = {
  play: async (ctx) => {
    const dialog = await openRemoval(ctx)
    await expect(await dialog.findByText('12 chapters only MangaDex lists')).toBeVisible()
    await expect(dialog.getByText('142 chapters stay')).toBeVisible()
    await expect(dialog.getByText('From Lanterns Over Kasumi, 2 other sources stay')).toBeVisible()
    await expect(dialog.getByText('They stay in the Files tab.')).toBeVisible()
    await ctx.userEvent.click(dialog.getByRole('radio', { name: 'Delete' }))
    await expect(await dialog.findByText('8 files are deleted')).toBeVisible()
    await expect(await dialog.findByText('They go to the recycle bin for 14 days.')).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Remove and clean up' })).toBeEnabled()
  },
}

export const RemoveStillCounting: Story = {
  parameters: { msw: seriesMsw(http.get(api('/sourcemapping/:id/removal'), () => neverResolve())) },
  play: async (ctx) => {
    await openRemoval(ctx)
  },
}

/** Nothing goes: the lines keep their places and say so. */
export const RemoveTakesNothing: Story = {
  parameters: { msw: seriesMsw(sourceRemoval({ removedChapters: 0, detachedFiles: 0 })) },
  play: async (ctx) => {
    const dialog = await openRemoval(ctx)
    await expect(await dialog.findByText('No chapter goes')).toBeVisible()
    await expect(dialog.getByText('No file changes')).toBeVisible()
    await expect(dialog.queryByRole('radio')).toBeNull()
  },
}

/** Until the other sources have a chapter snapshot nothing can be counted or cleaned up. */
export const RemoveNeedsRefresh: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping'), () =>
        HttpResponse.json(mappingsFor(1).map((m) => (m.sourceName === 'mangadex' ? m : { ...m, enabled: true, chapterSnapshotAt: null }))),
      ),
      http.get(api('/sourcemapping/:id/removal'), () => failWith(409, 'A refresh comes first')),
    ),
  },
  play: async (ctx) => {
    const dialog = await openRemoval(ctx)
    await expect(await dialog.findByText('One refresh required')).toBeVisible()
    await expect(dialog.getByText('Chapters only MangaDex lists')).toBeVisible()
    await expect(dialog.getByText('Files become unlinked')).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Remove and clean up' })).toBeDisabled()
  },
}

/** The recycle bin can't take the files: nothing is removed until the reader says permanently, or keeps them. */
export const RemoveBinRefuses: Story = {
  parameters: {
    msw: seriesMsw(
      http.post(api('/sourcemapping/:id/remove'), () =>
        HttpResponse.json({ code: 'error.recycleBin.unavailable', error: 'No recycle bin', permanentDeleteAvailable: true }, { status: 400 }),
      ),
    ),
  },
  play: async (ctx) => {
    const dialog = await openRemoval(ctx)
    await dialog.findByText('12 chapters only MangaDex lists')
    await ctx.userEvent.click(dialog.getByRole('radio', { name: 'Delete' }))
    await ctx.userEvent.click(dialog.getByRole('button', { name: 'Remove and clean up' }))
    await expect(await dialog.findByRole('button', { name: 'Delete permanently' })).toBeVisible()
    await expect(dialog.getByText('They are deleted for good.')).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Remove and clean up' })).toBeDisabled()
    await ctx.userEvent.click(dialog.getByRole('radio', { name: 'Keep' }))
    await expect(dialog.getByRole('button', { name: 'Remove and clean up' })).toBeEnabled()
  },
}

export const RemoveOnlyUnlinks: Story = {
  play: async (ctx) => {
    const dialog = await openRemoval(ctx)
    await ctx.userEvent.click(dialog.getByRole('button', { name: 'Only unlink' }))
    const second = within(
      await within(ctx.canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Only unlink MangaDex?' }),
    )
    await expect(second.getByRole('button', { name: 'Remove source only' })).toBeVisible()
  },
}

export const LinkSourceSearch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const open = await canvas.findByRole('button', { name: /link source/i })
    await waitFor(() => expect(open).toBeEnabled())
    await userEvent.click(open)
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Link a source' })
    // Opens seeded with the series title, so the first search runs without typing.
    await expect(await within(dialog).findByText('Lanterns Over Kasumi: Side Stories')).toBeVisible()
    await waitFor(() => expect(within(dialog).getAllByRole('link', { name: 'Open source page' })).toHaveLength(2))
  },
}

/** A source that doesn't answer is not a source without the title. */
export const LinkSourceSearchFails: Story = {
  parameters: { msw: seriesMsw(http.get(api('/search/source'), () => failWith(502, 'The site did not answer'))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const open = await canvas.findByRole('button', { name: /link source/i })
    await waitFor(() => expect(open).toBeEnabled())
    await userEvent.click(open)
    const dialog = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Link a source' }))
    await expect(await dialog.findByText("Couldn't search for that title")).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

/** A pasted address no source knows: an admin is offered to set the site up right here. */
export const PastedUrlNoSourceKnows: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/search/resolvesource'), () =>
        failWith(404, 'No source recognizes that URL.', 'error.search.noSourceRecognizesUrl')),
      ...settingsHandlers,
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const open = await canvas.findByRole('button', { name: /link source/i })
    await waitFor(() => expect(open).toBeEnabled())
    await userEvent.click(open)
    const dialog = await body.findByRole('dialog', { name: 'Link a source' })
    const field = within(dialog).getByRole('textbox', { name: 'Search or paste a series URL' })
    await userEvent.clear(field)
    await userEvent.type(field, 'https://quietpen.example/series/blue/')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Set up this site as a source' }))
    await expect(await body.findByRole('textbox', { name: 'Series page' })).toHaveValue('https://quietpen.example/series/blue/')
  },
}

export const MappingsFailToLoad: Story = {
  parameters: { msw: seriesMsw(http.get(api('/sourcemapping'), () => failWith(500))) },
}

/** The id and the last check sit behind the row's chevron; the id can still be copied there. */
export const RowDetails: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('MangaDex')
    await expect(canvas.queryByText(/Chapters last checked|Chapters never checked/)).toBeNull()
    const toggle = await canvas.findByRole('button', { name: 'Details for MangaDex' })
    await waitFor(() => expect(toggle).toHaveAttribute('aria-expanded', 'false'))
    await userEvent.click(toggle)
    await waitFor(() => expect(toggle).toHaveAttribute('aria-expanded', 'true'))
    await expect(await canvas.findByText('Source ID')).toBeVisible()
    await expect(await canvas.findByText(/Chapters last checked|Chapters never checked/)).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /copy/i })).toBeInTheDocument()
    await userEvent.click(toggle)
    await expect(canvas.queryByText('Source ID')).toBeNull()
  },
}
