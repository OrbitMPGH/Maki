import type { Meta, StoryObj } from '@storybook/react-vite'
import { Text } from '@mantine/core'
import { expect, waitFor, within } from 'storybook/test'
import { discoverPage, resetTabState } from '../../.storybook/mocks/discover'
import type { RecommendationFilters } from '../api/hooks'
import { CatalogueFilterBar, useCatalogueFilterSlots } from './CatalogueFilterBar'
import { useCatalogueFilters } from './CatalogueFilters'
import { Modal } from './ui/Modal'

function Harness({ initial, menu }: { initial?: RecommendationFilters; menu?: boolean }) {
  const filters = useCatalogueFilters(initial)
  const slots = useCatalogueFilterSlots(filters.controls, { creators: true })
  return (
    <CatalogueFilterBar slots={slots} isCustomized={filters.isCustomized} onReset={filters.reset} menu={menu} />
  )
}

const meta = {
  component: CatalogueFilterBar,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  // The slots come from the hooks inside the harness; this keeps the required props satisfied.
  args: { slots: [], isCustomized: false, onReset: () => {} },
  render: (args, { parameters }) => (
    <Harness initial={parameters.initial as RecommendationFilters | undefined} menu={args.menu} />
  ),
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof CatalogueFilterBar>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Genres' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText('Genres and tags')).toBeVisible()
  },
}

/** Inside an editor (the custom rail form) the bar has no overflow menu. */
export const WithoutMenu: Story = {
  args: { menu: false },
  play: async ({ canvas }) => {
    await canvas.findByRole('button', { name: 'Genres' })
    await expect(canvas.queryByRole('button', { name: 'More filter actions' })).toBeNull()
  },
}

export const WithActiveFilters: Story = {
  parameters: {
    initial: {
      types: ['manhwa'],
      statuses: ['releasing'],
      minRating: 70,
      minChapters: 20,
      maxChapters: 200,
      yearMin: 2018,
      rules: [
        { mode: 'all', terms: [{ kind: 'genre', name: 'Fantasy' }] },
        { mode: 'none', terms: [{ kind: 'tag', name: 'Gore' }] },
      ],
      credits: [{ name: 'Studio Lark', role: 'studio' }],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Studio Lark')).toBeVisible()
    await expect(await canvas.findByText('7.0+')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Reset' })).toBeVisible()
  },
}

/** A preset saved at 5.0, from before the uneven stops, keeps its value until the slider moves. */
/** Picked tags as rows with their levels; the button names each once with its level's dot. */
export const TagLevelsOpen: Story = {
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
        { mode: 'none', terms: [{ kind: 'tag', name: 'Gore', level: 'defining' }] },
      ],
    } satisfies RecommendationFilters,
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Genres:/ }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('radiogroup', { name: 'How strongly Revenge must apply' })).toBeVisible()
  },
}

/**
 * On a narrow bar Genres starts as a page of "Add filter". Picking a tag there moves the editor to
 * its own button, and the tag page then shows a single back header.
 */
export const TagPageUnderAddFilter: Story = {
  render: (args, { parameters }) => (
    <div style={{ width: 300 }}>
      <Harness initial={parameters.initial as RecommendationFilters | undefined} menu={args.menu} />
    </div>
  ),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Add filter' }))
    await userEvent.click(await body.findByRole('button', { name: /Genres/ }))
    await userEvent.type(await body.findByRole('textbox', { name: 'Search tags' }), 'rev')
    await userEvent.click(await body.findByRole('button', { name: 'Include Revenge' }))
    await userEvent.click(await body.findByRole('button', { name: 'More options for Revenge' }))
    await waitFor(() => expect(body.getAllByRole('button', { name: /Back/ })).toHaveLength(1))
    await expect(body.getByText('Match series where this tag is')).toBeInTheDocument()
    await userEvent.click(body.getByRole('button', { name: /Back/ }))
    await waitFor(() => expect(body.getByRole('textbox', { name: 'Search tags' })).toBeInTheDocument())
  },
}

export const RatingStops: Story = {
  parameters: { initial: { minRating: 50 } satisfies RecommendationFilters },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: /5\.0\+/ }))
    const thumb = await body.findByRole('slider', { name: 'Minimum rating' })
    thumb.focus()
    await userEvent.keyboard('{ArrowRight}')
    await expect(await canvas.findByText('6.8+')).toBeVisible()
    await expect(await body.findByText('Top 76% of popular series')).toBeVisible()
  },
}

/** Inside a modal every portal shares one node: a press in the editor keeps it open, one on the modal closes it. */
export const InsideModal: Story = {
  args: { menu: false },
  render: (args) => (
    <Modal opened onClose={() => {}} title="Rail">
      <Harness menu={args.menu} />
      <Text>Modal body</Text>
    </Modal>
  ),
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('button', { name: 'Genres' }))
    const heading = await body.findByText('Genres and tags')
    await userEvent.click(heading)
    await expect(heading).toBeVisible()
    await userEvent.click(await body.findByText('Modal body'))
    await waitFor(() => expect(body.queryByText('Genres and tags')).toBeNull())
  },
}
