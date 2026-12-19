import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { getHang, getJson } from '../../.storybook/mocks/api'
import { libraryHandlers, recommendationTags } from '../../.storybook/mocks/library'
import { calledWith, clickBtn, clickRole, dialogOf, isChecked, seeRole, seeText } from '../../.storybook/storyHelpers'
import type { CatalogueTerm, TagOption } from '../api/hooks'
import { TagBrowserModal } from './TagBrowserModal'

const withTags = (tags: TagOption[] = recommendationTags) => [getJson('/recommendations/tags', tags), ...libraryHandlers]
const modal = (el: HTMLElement, name = 'Browse tags to include') => dialogOf(name, el)
const meta = {
  component: TagBrowserModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn(), kinds: ['tag'], tone: 'include', value: [], onChange: fn() },
  parameters: { layout: 'fullscreen', msw: withTags() },
  render: function Render(args) {
    const [value, setValue] = useState<CatalogueTerm[]>(args.value)
    return <TagBrowserModal {...args} value={value} onChange={(terms) => { setValue(terms); args.onChange(terms) }} />
  },
} satisfies Meta<typeof TagBrowserModal>
export default meta
type Story = StoryObj<typeof meta>

export const IncludeTags: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await clickRole(d, userEvent, 'checkbox', 'Include Cooking')
    await calledWith(args.onChange, [{ kind: 'tag', name: 'Cooking' }])
    await seeText(d, '1 selected')
  },
}
export const ExcludeTags: Story = {
  args: { tone: 'exclude', value: [{ kind: 'tag', name: 'Cooking' }] },
  play: async ({ canvasElement }) => { await isChecked(await modal(canvasElement, 'Browse tags to exclude'), 'checkbox', 'Remove Cooking') },
}
export const GenresAndTags: Story = {
  args: { kinds: ['genre', 'tag'] },
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await userEvent.click((await d.findAllByRole('button', { name: 'Open Genres' }))[0])
    await waitFor(() => expect(d.getByRole('checkbox', { name: 'Include Fantasy' })).toBeVisible())
  },
}
export const BrowseIntoGroup: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await userEvent.click((await d.findAllByRole('button', { name: 'Open Character Traits' }))[0])
    await waitFor(() => expect(d.getByRole('checkbox', { name: 'Include Stoic' })).toBeVisible())
    await seeRole(d, 'button', 'All tags')
  },
}
export const PathPicksAndBack: Story = {
  args: { value: [{ kind: 'tag', name: 'Child Prodigy' }] },
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement), traits = await d.findByRole('button', { name: 'Open Character Traits' })
    await expect(within(traits).getByText('1 picked')).toBeVisible()
    await userEvent.click(traits)
    await clickBtn(d, userEvent, 'Open Genius')
    await waitFor(() => expect(d.getByRole('checkbox', { name: 'Include Genius' })).toBeVisible())
    await expect(d.getByText('This tag')).toBeInTheDocument()
    await clickBtn(d, userEvent, 'Character Traits')
    await waitFor(() => expect(d.getByRole('checkbox', { name: 'Include Stoic' })).toBeVisible())
    await userEvent.click(d.getByRole('button', { name: 'Remove Child Prodigy' }))
    await waitFor(() => expect(d.getByText('0 selected')).toBeInTheDocument())
  },
}
export const BackReturnsFocusToTheGroup: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await clickBtn(d, userEvent, 'Open Character Traits')
    await clickBtn(d, userEvent, 'Back')
    await waitFor(() => expect(canvasElement.ownerDocument.activeElement).toBe(d.getByRole('button', { name: 'Open Character Traits' })))
  },
}
export const SearchInsideGroup: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await clickBtn(d, userEvent, 'Open Locations')
    await userEvent.type(await d.findByRole('textbox'), 'i')
    await waitFor(() => expect(d.getByText('In Locations')).toBeVisible())
    await expect(d.getByText('Everywhere else')).toBeVisible()
    await userEvent.click(d.getByRole('button', { name: 'Show Island in the tree' }))
    await waitFor(() => expect(d.getByRole('checkbox', { name: 'Include Island' })).toBeVisible())
  },
}
export const SearchResults: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await userEvent.type(await d.findByRole('textbox'), 'school')
    await waitFor(() => expect(d.getByRole('checkbox', { name: 'Include College' })).toBeVisible())
  },
}
export const SearchNoMatches: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await userEvent.type(await d.findByRole('textbox'), 'qqqqq')
    await waitFor(() => expect(d.getByText('No matches')).toBeVisible())
  },
}
export const Loading: Story = { parameters: { msw: [getHang('/recommendations/tags'), ...libraryHandlers] } }
export const IndexNotBuilt: Story = {
  parameters: { msw: withTags([]) },
  play: async ({ canvasElement }) => { await seeText(await modal(canvasElement), 'Tags appear once the recommendation index is built') },
}
export const Closed: Story = { args: { opened: false } }
