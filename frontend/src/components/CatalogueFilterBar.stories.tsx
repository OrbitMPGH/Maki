import type { Meta, StoryObj } from '@storybook/react-vite'
import { Modal, Text } from '@mantine/core'
import { expect, waitFor } from 'storybook/test'
import { discoverPage, resetTabState } from '../../.storybook/mocks/discover'
import { bodyOf, clickBtn, clickText, noRole, seeRole, seeText } from '../../.storybook/storyHelpers'
import type { RecommendationFilters } from '../api/hooks'
import { CatalogueFilterBar, useCatalogueFilterSlots } from './CatalogueFilterBar'
import { useCatalogueFilters } from './CatalogueFilters'

function Harness({ initial, menu }: { initial?: RecommendationFilters; menu?: boolean }) {
  const f = useCatalogueFilters(initial)
  return <CatalogueFilterBar slots={useCatalogueFilterSlots(f.controls, { creators: true })} isCustomized={f.isCustomized} onReset={f.reset} menu={menu} />
}

const meta = {
  component: CatalogueFilterBar, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { slots: [], isCustomized: false, onReset: () => {} },
  render: (args, { parameters }) => <Harness initial={parameters.initial as RecommendationFilters | undefined} menu={args.menu} />,
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof CatalogueFilterBar>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => { await clickBtn(canvas, userEvent, 'Genres'); await seeText(bodyOf(canvasElement), 'Genres and tags') },
}
export const WithoutMenu: Story = {
  args: { menu: false },
  play: async ({ canvas }) => { await canvas.findByRole('button', { name: 'Genres' }); await noRole(canvas, 'button', 'More filter actions') },
}
export const WithActiveFilters: Story = {
  parameters: {
    initial: {
      types: ['manhwa'], statuses: ['releasing'], minRating: 70, minChapters: 20, maxChapters: 200, yearMin: 2018,
      rules: [{ mode: 'all', terms: [{ kind: 'genre', name: 'Fantasy' }] }, { mode: 'none', terms: [{ kind: 'tag', name: 'Gore' }] }],
      credits: [{ name: 'Studio Lark', role: 'studio' }],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas }) => { await seeText(canvas, 'Studio Lark', '7.0+'); await seeRole(canvas, 'button', 'Reset') },
}
export const TagLevelsOpen: Story = {
  parameters: {
    initial: {
      rules: [
        { mode: 'all', terms: [{ kind: 'tag', name: 'Romance', level: 'defining' }, { kind: 'tag', name: 'Revenge', level: 'core' }, { kind: 'tag', name: 'Magic', subtags: true }] },
        { mode: 'none', terms: [{ kind: 'tag', name: 'Gore', level: 'defining' }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas, canvasElement, userEvent }) => { await clickBtn(canvas, userEvent, /^Genres:/); await seeRole(bodyOf(canvasElement), 'radiogroup', 'How strongly Revenge must apply') },
}
export const TagPageUnderAddFilter: Story = {
  render: (args, { parameters }) => <div style={{ width: 300 }}><Harness initial={parameters.initial as RecommendationFilters | undefined} menu={args.menu} /></div>,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'Add filter')
    await clickBtn(b, userEvent, /Genres/)
    await userEvent.type(await b.findByRole('textbox', { name: 'Search tags' }), 'rev')
    await clickBtn(b, userEvent, 'Include Revenge')
    await clickBtn(b, userEvent, 'More options for Revenge')
    await waitFor(() => expect(b.getAllByRole('button', { name: /Back/ })).toHaveLength(1))
    await expect(b.getByText('Match series where this tag is')).toBeInTheDocument()
    await clickBtn(b, userEvent, /Back/)
    await waitFor(() => expect(b.getByRole('textbox', { name: 'Search tags' })).toBeInTheDocument())
  },
}
export const RatingStops: Story = {
  parameters: { initial: { minRating: 50 } satisfies RecommendationFilters },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, /5\.0\+/)
    ;(await b.findByRole('slider', { name: 'Minimum rating' })).focus()
    await userEvent.keyboard('{ArrowRight}')
    await seeText(canvas, '6.8+')
    await seeText(b, 'Top 76% of popular series')
  },
}
export const InsideModal: Story = {
  args: { menu: false },
  render: (args) => <Modal opened onClose={() => {}} title="Rail"><Harness menu={args.menu} /><Text>Modal body</Text></Modal>,
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(b, userEvent, 'Genres')
    await expect(await clickText(b, userEvent, 'Genres and tags')).toBeVisible()
    await clickText(b, userEvent, 'Modal body')
    await waitFor(() => expect(b.queryByText('Genres and tags')).toBeNull())
  },
}
