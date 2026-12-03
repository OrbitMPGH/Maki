import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, neverResolve } from '../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../.storybook/mocks/discover'
import type { CatalogueTerm, RecommendationFilters } from '../api/hooks'
import { FilterMatchCount, TermFilters, TermPicker, useTermFilters } from './CatalogueRules'

function Harness({ initial }: { initial?: RecommendationFilters }) {
  const terms = useTermFilters(null, initial)
  return <TermFilters controls={terms} />
}

const meta = {
  component: TermFilters,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: { controls: undefined as never },
  render: (_args, { parameters }) => <Harness initial={parameters.initial as RecommendationFilters | undefined} />,
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof TermFilters>

export default meta
type Story = StoryObj<typeof meta>

export const SimpleView: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Simple' })).toBeChecked())
  },
}

export const SimpleWithSelections: Story = {
  parameters: {
    initial: {
      rules: [
        { mode: 'all', terms: [{ kind: 'genre', name: 'Fantasy' }] },
        { mode: 'all', terms: [{ kind: 'tag', name: 'Found Family' }, { kind: 'tag', name: 'Travel' }] },
        { mode: 'none', terms: [{ kind: 'genre', name: 'Horror' }, { kind: 'tag', name: 'Gore' }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Found Family')).toBeVisible()
  },
}

export const RulesView: Story = {
  parameters: {
    initial: {
      rules: [
        { mode: 'any', terms: [{ kind: 'genre', name: 'Fantasy' }, { kind: 'genre', name: 'Sci-Fi' }] },
        { mode: 'all', terms: [{ kind: 'tag', name: 'School', subtags: true }] },
        { mode: 'none', terms: [{ kind: 'tag', name: 'Gore', level: 'defining' }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Rules' })).toBeChecked())
  },
}

export const RulesTagPage: Story = {
  parameters: {
    initial: {
      rules: [
        { mode: 'any', terms: [{ kind: 'genre', name: 'Fantasy' }, { kind: 'genre', name: 'Sci-Fi' }] },
        { mode: 'all', terms: [{ kind: 'tag', name: 'School', subtags: true }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More options for School' }))
    await userEvent.click(await canvas.findByRole('radio', { name: /^Core/ }))
    await waitFor(() => expect(canvas.getByRole('radio', { name: /^Core/ })).toBeChecked())
    // A rule has no other list to move to.
    await expect(canvas.queryByRole('button', { name: 'Exclude instead' })).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: /Back/ }))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Rules' })).toBeChecked())
  },
}

export const SwitchToRules: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByText('Rules'))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Rules' })).toBeChecked())
  },
}

export const TagLevels: Story = {
  parameters: {
    initial: {
      rules: [
        {
          mode: 'all',
          terms: [
            { kind: 'tag', name: 'Romance', level: 'defining' },
            { kind: 'tag', name: 'Revenge', level: 'core' },
            { kind: 'tag', name: 'Magic', subtags: true },
          ],
        },
        { mode: 'none', terms: [{ kind: 'tag', name: 'Gore', central: true }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('+2')).toBeVisible()
    await expect(await canvas.findByText('Genre')).toBeVisible()
    const revenge = await canvas.findByRole('radiogroup', { name: 'How strongly Revenge must apply' })
    await waitFor(() => expect(within(revenge).getByRole('radio', { name: 'Core' })).toBeChecked())
    const gore = await canvas.findByRole('radiogroup', { name: 'How strongly Gore must apply' })
    await waitFor(() => expect(within(gore).getByRole('radio', { name: 'Defining' })).toBeChecked())
  },
}

export const GenreChipPicksTheTag: Story = {
  play: async ({ canvas, userEvent }) => {
    // The chip links to the tag once the tag list is in; a search result shows it has arrived.
    const search = await canvas.findByRole('textbox', { name: 'Search tags' })
    await userEvent.type(search, 'roma')
    await canvas.findByRole('button', { name: 'Include Romance' })
    await userEvent.clear(search)
    await userEvent.click(await canvas.findByRole('button', { name: 'Romance' }))
    await expect(await canvas.findByText('Genre')).toBeVisible()
    const romance = await canvas.findByRole('radiogroup', { name: 'How strongly Romance must apply' })
    await waitFor(() => expect(within(romance).getByRole('radio', { name: 'Defining' })).toBeChecked())
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Romance: required' })).toBeInTheDocument())
  },
}

export const TagPage: Story = {
  parameters: {
    initial: {
      rules: [{ mode: 'all', terms: [{ kind: 'tag', name: 'Romance', level: 'defining' }] }],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More options for Romance' }))
    // The page slides in, so its text fades up from transparent.
    await waitFor(() => expect(canvas.getByText('Match series where this tag is')).toBeVisible())
    await waitFor(() => expect(canvas.getByText('13,657')).toBeVisible())
    await userEvent.click(await canvas.findByRole('radio', { name: /^Core/ }))
    await userEvent.click(await canvas.findByRole('button', { name: /Back/ }))
    const romance = await canvas.findByRole('radiogroup', { name: 'How strongly Romance must apply' })
    await waitFor(() => expect(within(romance).getByRole('radio', { name: 'Core' })).toBeChecked())
  },
}

export const TagPageExplainsLoanword: Story = {
  parameters: {
    initial: {
      rules: [{ mode: 'all', terms: [{ kind: 'tag', name: 'Isekai' }] }],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More options for Isekai' }))
    await waitFor(() => expect(canvas.getByText('Match series where this tag is')).toBeVisible())
    await waitFor(() => expect(canvas.getByText('異世界')).toBeVisible())
    await waitFor(() => expect(canvas.getByText(/transported to, or reborn in, another world/)).toBeVisible())
  },
}

export const SearchIncludesAndExcludes: Story = {
  play: async ({ canvas, userEvent }) => {
    const search = await canvas.findByRole('textbox', { name: 'Search tags' })
    await userEvent.type(search, 'rev')
    await userEvent.click(await canvas.findByRole('button', { name: 'Include Revenge' }))
    await expect(await canvas.findByRole('radiogroup', { name: 'How strongly Revenge must apply' })).toBeVisible()
    await userEvent.type(search, 'gore{Shift>}{Enter}{/Shift}')
    await expect(await canvas.findByRole('radiogroup', { name: 'How strongly Gore must apply' })).toBeVisible()
  },
}

function PickerHarness({ tone, initial }: { tone: 'include' | 'exclude'; initial?: CatalogueTerm[] }) {
  const [value, setValue] = useState<CatalogueTerm[]>(initial ?? [])
  return (
    <div style={{ maxWidth: 480 }}>
      <TermPicker label="Tags" kinds={['genre', 'tag']} tone={tone} value={value} onChange={setValue} />
    </div>
  )
}

export const PickerInclude: StoryObj = {
  render: () => <PickerHarness tone="include" />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'cook')
    await userEvent.click(await canvas.findByRole('button', { name: 'Include Cooking' }))
    await expect(await canvas.findByText('Cooking')).toBeVisible()
  },
}

export const PickerExclude: StoryObj = {
  render: () => (
    <PickerHarness
      tone="exclude"
      initial={[
        { kind: 'genre', name: 'Horror' },
        { kind: 'tag', name: 'Gore' },
      ]}
    />
  ),
}

export const PickerSearchExcludes: StoryObj = {
  render: () => <PickerHarness tone="exclude" />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'cook')
    await userEvent.click(await canvas.findByRole('button', { name: 'Exclude Cooking' }))
    await expect(await canvas.findByText('Cooking')).toBeVisible()
  },
}

export const MoveReplacesTheOtherLevel: Story = {
  parameters: {
    initial: {
      rules: [
        { mode: 'all', terms: [{ kind: 'tag', name: 'School', level: 'defining' }] },
        { mode: 'none', terms: [{ kind: 'tag', name: 'School' }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas, userEvent }) => {
    const opens = await canvas.findAllByRole('button', { name: 'More options for School' })
    await userEvent.click(opens[0])
    await userEvent.click(await canvas.findByRole('button', { name: 'Exclude instead' }))
    // The page follows the tag to its new list; going back shows one School row.
    await expect(await canvas.findByRole('button', { name: 'Include instead' })).toBeInTheDocument()
    await userEvent.click(await canvas.findByRole('button', { name: /Back/ }))
    await waitFor(() => expect(canvas.getAllByRole('radiogroup', { name: 'How strongly School must apply' })).toHaveLength(1))
    const school = canvas.getByRole('radiogroup', { name: 'How strongly School must apply' })
    await expect(within(school).getByRole('radio', { name: 'Defining' })).toBeChecked()
  },
}

export const PickerSearch: StoryObj = {
  render: () => <PickerHarness tone="include" />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'det')
    await expect(await canvas.findByRole('button', { name: 'Include Detective' })).toBeInTheDocument()
  },
}

export const MatchCount: StoryObj = {
  render: () => <FilterMatchCount filters={{ types: ['manhwa'] }} />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('128 series match', {}, { timeout: 3000 })).toBeVisible()
  },
}

export const MatchCountSingular: StoryObj = {
  render: () => <FilterMatchCount filters={{ credits: [{ name: 'Studio Lark', role: 'studio' }] }} />,
  parameters: {
    msw: discoverPage(http.post(api('/recommendations/discover/count'), () => HttpResponse.json({ count: 1 }))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1 series matches', {}, { timeout: 3000 })).toBeVisible()
  },
}

export const MatchCountPending: StoryObj = {
  render: () => <FilterMatchCount filters={{ types: ['manhwa'] }} />,
  parameters: { msw: discoverPage(http.post(api('/recommendations/discover/count'), () => neverResolve())) },
}
