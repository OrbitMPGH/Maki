import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { api, neverResolve, postJson } from '../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../.storybook/mocks/discover'
import { clickBtn, clickRole, clickText, isChecked, noRole, seeRole, seeText, textPlay, type Scope, type TextMatch } from '../../.storybook/storyHelpers'
import type { CatalogueTerm, RecommendationFilters } from '../api/hooks'
import { FilterMatchCount, TermFilters, TermPicker, useTermFilters } from './CatalogueRules'

function Harness({ initial }: { initial?: RecommendationFilters }) { return <TermFilters controls={useTermFilters(null, initial)} /> }
const meta = {
  component: TermFilters, tags: ['ai-generated'], beforeEach: resetTabState, args: { controls: undefined as never },
  render: (_args, { parameters }) => <Harness initial={parameters.initial as RecommendationFilters | undefined} />,
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof TermFilters>
export default meta
type Story = StoryObj<typeof meta>
type Rules = NonNullable<RecommendationFilters['rules']>

const tag = (name: string, extra?: Partial<CatalogueTerm>): CatalogueTerm => ({ kind: 'tag', name, ...extra })
const genre = (name: string): CatalogueTerm => ({ kind: 'genre', name })
const rulesStory = (play: Story['play'], ...rules: Rules): Story => ({ ...(rules.length ? { parameters: { initial: { rules } satisfies RecommendationFilters } } : {}), play })
const levelIs = async (c: Scope, name: string, level: string) => isChecked(within(await c.findByRole('radiogroup', { name: `How strongly ${name} must apply` })), 'radio', level)
const waitVisible = async (c: Scope, ...texts: TextMatch[]) => { for (const t of texts) await waitFor(() => expect(c.getByText(t)).toBeVisible()) }

export const SimpleView = rulesStory(async ({ canvas }) => { await isChecked(canvas, 'radio', 'Simple') })
export const SimpleWithSelections = rulesStory(textPlay('Found Family'), { mode: 'all', terms: [genre('Fantasy')] }, { mode: 'all', terms: [tag('Found Family'), tag('Travel')] }, { mode: 'none', terms: [genre('Horror'), tag('Gore')] })
export const RulesView = rulesStory(async ({ canvas }) => { await isChecked(canvas, 'radio', 'Rules') }, { mode: 'any', terms: [genre('Fantasy'), genre('Sci-Fi')] }, { mode: 'all', terms: [tag('School', { subtags: true })] }, { mode: 'none', terms: [tag('Gore', { level: 'defining' })] })
export const RulesTagPage = rulesStory(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'More options for School')
  await clickRole(canvas, userEvent, 'radio', /^Core/)
  await isChecked(canvas, 'radio', /^Core/)
  await noRole(canvas, 'button', 'Exclude instead')
  await clickBtn(canvas, userEvent, /Back/)
  await isChecked(canvas, 'radio', 'Rules')
}, { mode: 'any', terms: [genre('Fantasy'), genre('Sci-Fi')] }, { mode: 'all', terms: [tag('School', { subtags: true })] })
export const SwitchToRules = rulesStory(async ({ canvas, userEvent }) => { await clickText(canvas, userEvent, 'Rules'); await isChecked(canvas, 'radio', 'Rules') })
export const TagLevels = rulesStory(async ({ canvas }) => {
  await seeText(canvas, '+2', 'Genre')
  await levelIs(canvas, 'Revenge', 'Core')
  await levelIs(canvas, 'Gore', 'Defining')
}, { mode: 'all', terms: [tag('Romance', { level: 'defining' }), tag('Revenge', { level: 'core' }), tag('Magic', { subtags: true })] }, { mode: 'none', terms: [tag('Gore', { central: true })] })
export const GenreChipPicksTheTag = rulesStory(async ({ canvas, userEvent }) => {
  const search = await canvas.findByRole('textbox', { name: 'Search tags' })
  await userEvent.type(search, 'roma')
  await canvas.findByRole('button', { name: 'Include Romance' })
  await userEvent.clear(search)
  await clickBtn(canvas, userEvent, 'Romance')
  await seeText(canvas, 'Genre')
  await levelIs(canvas, 'Romance', 'Defining')
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Romance: required' })).toBeInTheDocument())
})
export const TagPage = rulesStory(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'More options for Romance')
  await waitVisible(canvas, 'Match series where this tag is', '13,657')
  await clickRole(canvas, userEvent, 'radio', /^Core/)
  await clickBtn(canvas, userEvent, /Back/)
  await levelIs(canvas, 'Romance', 'Core')
}, { mode: 'all', terms: [tag('Romance', { level: 'defining' })] })
export const TagPageExplainsLoanword = rulesStory(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'More options for Isekai')
  await waitVisible(canvas, 'Match series where this tag is', '異世界', /transported to, or reborn in, another world/)
}, { mode: 'all', terms: [tag('Isekai')] })
export const SearchIncludesAndExcludes = rulesStory(async ({ canvas, userEvent }) => {
  const search = await canvas.findByRole('textbox', { name: 'Search tags' })
  await userEvent.type(search, 'rev')
  await clickBtn(canvas, userEvent, 'Include Revenge')
  await seeRole(canvas, 'radiogroup', 'How strongly Revenge must apply')
  await userEvent.type(search, 'gore{Shift>}{Enter}{/Shift}')
  await seeRole(canvas, 'radiogroup', 'How strongly Gore must apply')
})

function PickerHarness({ tone, initial }: { tone: 'include' | 'exclude'; initial?: CatalogueTerm[] }) {
  const [value, setValue] = useState<CatalogueTerm[]>(initial ?? [])
  return <div style={{ maxWidth: 480 }}><TermPicker label="Tags" kinds={['genre', 'tag']} tone={tone} value={value} onChange={setValue} /></div>
}
const pickerPick = (tone: 'include' | 'exclude', btn: string): StoryObj => ({
  render: () => <PickerHarness tone={tone} />,
  play: async ({ canvas, userEvent }) => { await userEvent.type(await canvas.findByRole('textbox'), 'cook'); await clickBtn(canvas, userEvent, btn); await seeText(canvas, 'Cooking') },
})
export const PickerInclude = pickerPick('include', 'Include Cooking')
export const PickerExclude: StoryObj = { render: () => <PickerHarness tone="exclude" initial={[genre('Horror'), tag('Gore')]} /> }
export const PickerSearchExcludes = pickerPick('exclude', 'Exclude Cooking')
export const MoveReplacesTheOtherLevel = rulesStory(async ({ canvas, userEvent }) => {
  await userEvent.click((await canvas.findAllByRole('button', { name: 'More options for School' }))[0])
  await clickBtn(canvas, userEvent, 'Exclude instead')
  await expect(await canvas.findByRole('button', { name: 'Include instead' })).toBeInTheDocument()
  await clickBtn(canvas, userEvent, /Back/)
  await waitFor(() => expect(canvas.getAllByRole('radiogroup', { name: 'How strongly School must apply' })).toHaveLength(1))
  await levelIs(canvas, 'School', 'Defining')
}, { mode: 'all', terms: [tag('School', { level: 'defining' })] }, { mode: 'none', terms: [tag('School')] })

const countStory = (filters: RecommendationFilters, text?: string, msw?: ReturnType<typeof discoverPage>): StoryObj => ({
  render: () => <FilterMatchCount filters={filters} />, ...(msw ? { parameters: { msw } } : {}),
  ...(text ? { play: async ({ canvas }) => { await expect(await canvas.findByText(text, {}, { timeout: 3000 })).toBeVisible() } } : {}),
})
export const MatchCount = countStory({ types: ['manhwa'] }, '128 series match')
export const MatchCountSingular = countStory({ credits: [{ name: 'Studio Lark', role: 'studio' }] }, '1 series matches', discoverPage(postJson('/recommendations/discover/count', { count: 1 })))
export const MatchCountPending = countStory({ types: ['manhwa'] }, undefined, discoverPage(http.post(api('/recommendations/discover/count'), neverResolve)))
