import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { clickBtn, clickRole, dialogOf, isDisabled, phoneViewport, seeRole, type ClickUser } from '../../../.storybook/storyHelpers'
import { LibraryFilterPanel, type FilterOption, type LibraryFilterOptions, type LibraryFilterSetters, type LibraryFilterValues } from './LibraryFilterPanel'

const pairs = (...entries: [string, string][]): FilterOption[] => entries.map(([value, label]) => ({ value, label }))
const anyPairs = (...entries: [string, string][]): FilterOption[] => pairs(['all', 'Any'], ...entries)
const counted = (...entries: [string, number][]): FilterOption[] => entries.map(([name, n]) => ({ value: name, name, label: `${name} (${n})` }))

const OPTIONS: LibraryFilterOptions = {
  statuses: ['Ongoing', 'Completed', 'Hiatus', 'Cancelled'].map((l) => ({ value: l, label: l })),
  types: pairs(['manga', 'Manga'], ['manhwa', 'Manhwa'], ['manhua', 'Manhua']),
  contentRatings: pairs(['safe', 'Safe'], ['suggestive', 'Suggestive']),
  readingStatuses: pairs(['PlanToRead', 'Plan to read'], ['Reading', 'Reading'], ['OnHold', 'On hold'], ['Dropped', 'Dropped']),
  credits: counted(['Aoi Mizuhara', 4], ['Ren Takeda', 2]), publishers: counted(['Lantern Press', 3]),
  tags: [{ value: '1', name: 'Favourites', label: 'Favourites (5)' }, { value: '2', name: 'Reread', label: 'Reread (2)' }],
  genres: counted(['Action', 9], ['Fantasy', 8], ['Romance', 6], ['Comedy', 5], ['Drama', 5], ['Mystery', 4], ['Slice of Life', 3], ['Sci-Fi', 3], ['Horror', 2], ['Sports', 1]),
  metaTags: counted(['Time Travel', 3], ['Found Family', 2]), sources: counted(['MangaDex', 10], ['Comick', 4]), fileSources: counted(['MangaDex', 8]),
  rootFolders: pairs(['1', '/library/manga'], ['2', '/library/manhwa']),
  overrides: pairs(['readFileCleanup', 'Read file cleanup'], ['pageConversion', 'Page conversion']),
  qualityProfiles: anyPairs(['default', 'Instance default']), sourceStates: anyPairs(['none', 'No sources linked']),
  chapterModes: pairs(['downloaded', 'Downloaded'], ['total', 'Total']), ratingStates: anyPairs(['rated', 'Rated'], ['unrated', 'Unrated']),
  matchModes: pairs(['any', 'Any'], ['all', 'All']),
}
const EMPTY: LibraryFilterValues = {
  status: 'all', types: [], contentRatings: [], readingStatuses: [], chapterMode: 'downloaded', chapterMin: null, chapterMax: null, yearMin: null, yearMax: null, addedWithin: null,
  credits: [], publishers: [], anime: 'all', clash: 'all', tags: [], tagMatch: 'any', excludeTags: [], untaggedOnly: false,
  genres: [], genreMatch: 'any', excludeGenres: [], metaTags: [], metaTagMatch: 'any', ratingState: 'all', ratingRange: [1, 10], communityRange: [0, 10], readRange: [0, 100],
  monitored: 'all', qualityProfile: 'all', completeness: 'all', sourceState: 'all', sources: [], sourceMatch: 'any', fileSources: [], fileSourceMatch: 'any',
  rootFolders: [], incognito: 'all', muted: 'all', overrides: [],
}
const [onClose, onManageTags] = [fn(), fn()]

function Harness({ initial }: { initial?: Partial<LibraryFilterValues> }) {
  const [values, setValues] = useState<LibraryFilterValues>({ ...EMPTY, ...initial })
  const set = Object.fromEntries(Object.keys(EMPTY).map((k) => [k, (value: unknown) => setValues((v) => ({ ...v, [k]: value }))])) as LibraryFilterSetters
  const active = Object.entries(values).filter(([k, v]) => JSON.stringify(v) !== JSON.stringify(EMPTY[k as keyof LibraryFilterValues])).length
  return (
    <LibraryFilterPanel opened onClose={onClose} values={values} set={set} options={OPTIONS} hasCommunityRatings readTracking showRootFolder
      shownCount={Math.max(0, 14 - active * 3)} activeCount={active} onReset={() => setValues(EMPTY)} onManageTags={onManageTags} />
  )
}

const meta = { component: Harness, tags: ['ai-generated'], parameters: { layout: 'fullscreen' } } satisfies Meta<typeof Harness>
export default meta
type Story = StoryObj<typeof meta>
const openPage = async (el: HTMLElement, user: ClickUser, btn: RegExp) => { const d = await dialogOf('Filters', el); await clickBtn(d, user, btn); return d }

export const Root: Story = {
  args: { initial: { status: 'Ongoing', readingStatuses: ['Reading'], yearMin: 2010, yearMax: 2024 } },
  play: async ({ canvasElement, userEvent }) => {
    const d = await dialogOf('Filters', canvasElement)
    await seeRole(d, 'group', 'Status')
    await expect(await d.findByRole('button', { name: 'Ongoing', pressed: true })).toBeVisible()
    await seeRole(d, 'button', /^Year 2010 to 2024/)
    await seeRole(d, 'button', /^Content rating Any/)
    await userEvent.click(await d.findByRole('button', { name: 'Fantasy', pressed: false }))
    await seeRole(d, 'button', /^Genres Fantasy/)
    await clickBtn(d, userEvent, 'Done')
    await waitFor(() => expect(onClose).toHaveBeenCalled())
  },
}
export const SinglePickPage: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await openPage(canvasElement, userEvent, /^Completeness/)
    await seeRole(d, 'radiogroup', 'Completeness')
    await clickRole(d, userEvent, 'radio', 'Complete')
    await waitFor(() => expect(d.getByRole('button', { name: /^Completeness Complete/ })).toHaveFocus())
  },
}
export const GenresIncludeAndLeaveOut: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await openPage(canvasElement, userEvent, /^Genres/)
    await seeRole(d, 'textbox', 'Search Genres')
    const box = (name: RegExp) => d.getByRole('checkbox', { name })
    const check = async (re: RegExp) => { await clickRole(d, userEvent, 'checkbox', re); await waitFor(() => expect(box(re)).toHaveAttribute('aria-checked', 'true')) }
    await check(/^Horror/)
    await userEvent.click(box(/^Horror/))
    await waitFor(() => expect(box(/^Horror/)).toHaveAccessibleName(/Left out$/))
    await expect(box(/^Horror/)).toHaveAttribute('aria-checked', 'false')
    await expect(d.getByRole('group', { name: 'Genres' })).toHaveAccessibleDescription(/Tap once to include/)
    await expect(box(/^Horror/)).toHaveAccessibleName(/Left out/)
    await check(/^Action/)
    await check(/^Drama/)
    await expect(await d.findByRole('radio', { name: 'All' })).toBeInTheDocument()
    await userEvent.type(await d.findByRole('textbox', { name: 'Search Genres' }), 'sci')
    await waitFor(() => expect(d.getAllByRole('checkbox')).toHaveLength(1))
    await clickBtn(d, userEvent, 'Back Genres')
    await seeRole(d, 'button', /^Genres 2 in, 1 out/)
  },
}
export const RangePage: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await openPage(canvasElement, userEvent, /^Year/)
    await userEvent.type(await d.findByRole('textbox', { name: 'Earliest year' }), '2015')
    await clickBtn(d, userEvent, 'Back Year')
    await seeRole(d, 'button', /^Year From 2015/)
    await clickBtn(d, userEvent, /^Read Any/)
    await seeRole(d, 'slider', 'Read from')
    await seeRole(d, 'slider', 'Read to')
  },
}
export const YourTagsPage: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await openPage(canvasElement, userEvent, /^Your tags/)
    await clickRole(d, userEvent, 'switch', /Untagged only/)
    await isDisabled(d, 'checkbox', /^Favourites/)
    await clickBtn(d, userEvent, 'Manage tags')
    await waitFor(() => expect(onManageTags).toHaveBeenCalled())
  },
}
export const PhoneWidth: Story = {
  ...phoneViewport,
  play: async ({ canvasElement }) => {
    const doc = canvasElement.ownerDocument
    const dialog = await within(doc.body).findByRole('dialog', { name: 'Filters' })
    const content = dialog.closest('.library-filter-drawer') ?? dialog
    await waitFor(() => expect(Math.round(content.getBoundingClientRect().width)).toBe(doc.documentElement.clientWidth))
    await expect(doc.documentElement.scrollWidth).toBeLessThanOrEqual(doc.documentElement.clientWidth)
    await seeRole(within(dialog), 'button', 'Done')
  },
}
