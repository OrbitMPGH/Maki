import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getFail, getJson, hoursAgo, spyJson } from '../../.storybook/mocks/api'
import { mappingsFor, seriesMsw, sourceOrderFor } from '../../.storybook/mocks/series'
import { settingsHandlers } from '../../.storybook/mocks/settings'
import { bodyOf, clickBtn, dialogOf, noRole, noText, phoneViewport, rolePlay, seeRole, seeText, textPlay, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import type { ScoutSnapshot, SourceOrderDto } from '../api/upgrades'
import { SourceMappingsSection } from './SourceMappingsSection'

type ScoutSrc = ScoutSnapshot['sources'][number]
const src = (mappingId: number, state: ScoutSrc['state'], done = 3, measured = done, problem: ScoutSrc['problem'] = null): ScoutSrc =>
  ({ mappingId, state, planned: 3, done, measured, problem })
const finishedScout: ScoutSnapshot = {
  running: false, probes: 6, done: 6, measured: 6, startedAtUtc: hoursAgo(2), finishedAtUtc: hoursAgo(1),
  chapters: ['Ch. 12', 'Ch. 60', 'Ch. 131'], sources: [src(11, 'done'), src(12, 'done')],
}
const msw = (...h: Parameters<typeof seriesMsw>) => ({ parameters: { msw: seriesMsw(...h) } })
const withOrder = (patch: Partial<SourceOrderDto>) => msw(getJson('/sourcemapping/quality', { ...sourceOrderFor(1), ...patch }))
const sourceRows = (el: HTMLElement) => [...el.querySelectorAll('.sources-table tbody tr td:nth-child(2)')].map((td) => td.textContent ?? '')
async function openLinkModal(canvas: Scope, u: ClickUser, el: HTMLElement) {
  const open = await canvas.findByRole('button', { name: /link source/i })
  await waitFor(() => expect(open).toBeEnabled())
  await u.click(open)
  return dialogOf('Link a source', el)
}
const nearMisses = [{
  id: 1, sourceName: 'weebcentral', sourceSeriesId: 'kasumi-lanterns', title: 'Kasumi no Chochin',
  url: 'https://weebcentral.example/series/kasumi-lanterns', coverUrl: null, author: 'Aoi Hoshino',
  language: 'en', description: 'A lantern keeper in a mountain village guards the lights that guide the dead home.', score: 0.52,
}]
const meta = { component: SourceMappingsSection, tags: ['ai-generated'], args: { seriesId: 1, seriesTitle: 'Lanterns Over Kasumi' }, parameters: { layout: 'padded', msw: seriesMsw() } } satisfies Meta<typeof SourceMappingsSection>
export default meta
type Story = StoryObj<typeof meta>

export const Linked: Story = { play: textPlay('MangaDex', 'Comick') }
export const Narrow: Story = {
  ...phoneViewport,
  play: async ({ canvas }) => {
    await seeText(canvas, 'Comick', 'Error')
    const controls = [...(await canvas.findAllByRole('switch', { name: / enabled$/ })), ...canvas.getAllByRole('button', { name: /^Remove mapping for / })]
    for (const c of controls) await expect(c.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
  },
}
export const NoSourcesLinked: Story = { ...msw(getJson('/sourcemapping', [])), play: textPlay(/No sources linked/) }
export const NearMissSuggestion: Story = {
  ...msw(getJson('/sourcemapping', mappingsFor(1).slice(0, 1)), getJson('/sourcemapping/nearmisses', nearMisses)),
  play: async ({ canvas }) => { await seeText(canvas, 'Is this it?', 'Kasumi no Chochin'); await seeRole(canvas, 'button', /^Link Kasumi no Chochin/) },
}
export const NearMissWithNothingLinked: Story = {
  ...msw(getJson('/sourcemapping', []), getJson('/sourcemapping/nearmisses', nearMisses)),
  play: async ({ canvas }) => { await seeText(canvas, 'Is this it?'); await seeRole(canvas, 'button', /^Dismiss Kasumi no Chochin/) },
}
export const MatchingInBackground: Story = {
  args: { matching: true }, ...msw(getJson('/sourcemapping', [])),
  play: textPlay(/Searching sources for a match|Matching the remaining sources/),
}
const reordered = fn()
export const ManualPriorityOrder: Story = {
  ...msw(
    getJson('/sourcemapping', mappingsFor(1).map((m) => ({ ...m, priority: m.id === 11 ? 2 : m.id === 12 ? 1 : 3 }))),
    getJson('/sourcemapping/quality', { ...sourceOrderFor(1), order: [12, 11, 13] }),
    spyJson('put', '/sourcemapping/priority', (body) => reordered(body), []),
  ),
  beforeEach: () => { reordered.mockClear() },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, 'Order')
    await waitFor(() => expect(sourceRows(canvasElement).slice(0, 2).map((s) => s.slice(0, 6))).toEqual(['Comick', 'MangaD']))
    await clickBtn(canvas, userEvent, 'Move Comick down')
    await waitFor(() => expect(reordered).toHaveBeenCalledWith({ seriesId: 1, orderedMappingIds: [11, 12, 13] }))
  },
}
export const BestQualityOrder: Story = {
  ...withOrder({ seriesMode: 'quality', mode: 'quality', order: [12, 11, 13], qualityOrder: [12, 11] }),
  play: async ({ canvas, canvasElement }) => {
    await seeText(canvas, 'Order')
    await waitFor(() => expect(sourceRows(canvasElement).slice(0, 2).map((s) => s.slice(0, 6))).toEqual(['Comick', 'MangaD']))
    await noRole(canvas, 'spinbutton')
  },
}
export const DemotedSourcesTriedLast: Story = {
  ...withOrder({ seriesMode: 'quality', mode: 'quality', demoted: { 11: 'truncated', 12: 'unreliable' } }),
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByText('Tried last')).toHaveLength(2)) },
}
export const MeasurementRunning: Story = {
  ...withOrder({ scout: { ...finishedScout, running: true, done: 2, measured: 2, finishedAtUtc: null, sources: [src(11, 'measuring', 2), src(12, 'waiting', 0)] } }),
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByText(/Measuring/).length).toBeGreaterThan(0)) },
}
export const MeasurementFinishedSuggestsReorder: Story = {
  ...withOrder({ scout: finishedScout, order: [12, 11, 13], qualityOrder: [11, 12] }),
  play: rolePlay('button', 'Use best quality first'),
}
export const MeasurementFailed: Story = {
  ...withOrder({ scout: { ...finishedScout, measured: 0, sources: [src(11, 'failed', 3, 0, 'failed'), src(12, 'failed', 3, 0, 'cooldown')] } }),
  play: textPlay(/Nothing could be measured/),
}
export const SourceSwitchedOffGlobally: Story = {
  ...msw(getJson('/sourcemapping', [{ ...mappingsFor(1)[0], sourceName: 'shonenplaza' }, ...mappingsFor(1).slice(1)])),
  play: textPlay('Source off'),
}
export const RemoveAsksForCleanup: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Remove mapping/ }))[0])
    const dialog = await bodyOf(canvasElement).findByRole('dialog')
    await waitFor(() => expect(dialog).toHaveTextContent(/Remove/))
    await seeRole(await dialogOf(undefined, canvasElement), 'button', 'Remove and clean up')
  },
}
export const LinkSourceSearch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openLinkModal(canvas, userEvent, canvasElement)
    await seeText(dialog, 'Lanterns Over Kasumi: Side Stories')
    await waitFor(() => expect(dialog.getAllByRole('link', { name: 'Open source page' })).toHaveLength(2))
  },
}
export const PastedUrlNoSourceKnows: Story = {
  ...msw(getFail('/search/resolvesource', 404, 'No source recognizes that URL.', 'error.search.noSourceRecognizesUrl'), ...settingsHandlers),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openLinkModal(canvas, userEvent, canvasElement)
    const field = dialog.getByRole('textbox', { name: 'Search or paste a series URL' })
    await userEvent.clear(field)
    await userEvent.type(field, 'https://quietpen.example/series/blue/')
    await clickBtn(dialog, userEvent, 'Set up this site as a source')
    await expect(await bodyOf(canvasElement).findByRole('textbox', { name: 'Series page' })).toHaveValue('https://quietpen.example/series/blue/')
  },
}
export const MappingsFailToLoad: Story = msw(getFail('/sourcemapping', 500))
export const RowDetails: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('MangaDex')
    await noText(canvas, /Chapters last checked|Chapters never checked/)
    const toggle = await canvas.findByRole('button', { name: 'Details for MangaDex' })
    await waitFor(() => expect(toggle).toHaveAttribute('aria-expanded', 'false'))
    await userEvent.click(toggle)
    await waitFor(() => expect(toggle).toHaveAttribute('aria-expanded', 'true'))
    await seeText(canvas, 'Source ID', /Chapters last checked|Chapters never checked/)
    await expect(await canvas.findByRole('button', { name: /copy/i })).toBeInTheDocument()
    await userEvent.click(toggle)
    await noText(canvas, 'Source ID')
  },
}
