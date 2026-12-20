import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import type { MetadataChange } from '../../api/seriesMetadata'
import { daysAgo, getFail, getHang, getJson, hoursAgo } from '../../../.storybook/mocks/api'
import { bodyOf, dialogOf, noText, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { MetadataHistoryModal } from './MetadataHistoryModal'

const PATH = '/series/:id/metadata/history'
const chg = (id: number, field: MetadataChange['field'], oldValue: string | null, newValue: string | null, source: MetadataChange['source'], userName: string | null, changedAt: string): MetadataChange =>
  ({ id, field, oldValue, newValue, source, userName, changedAt })
const history: MetadataChange[] = [
  chg(6, 'status', 'ongoing', 'hiatus', 'refresh', null, hoursAgo(5)), chg(5, 'totalChapters', '140', '142', 'refresh', null, daysAgo(3)),
  chg(4, 'title', 'Lanterns Over Kasumi', 'Lanterns over Kasumi Valley', 'user', 'maki', daysAgo(9)),
  chg(3, 'genres', 'Fantasy, Adventure', 'Fantasy, Adventure, Drama', 'user', null, daysAgo(20)),
  chg(2, 'overview', null, null, 'user', 'maki', daysAgo(30)), chg(1, 'cover', null, null, 'user', 'maki', daysAgo(44)),
]
const meta = { component: MetadataHistoryModal, tags: ['ai-generated'], args: { seriesId: 1, opened: true, onClose: fn() }, parameters: { msw: [getJson(PATH, history)] } } satisfies Meta<typeof MetadataHistoryModal>
export default meta
type Story = StoryObj<typeof meta>
export const WithChanges: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: 'Metadata history' })
    await waitFor(() => expect(within(dialog).getAllByText(/Metadata refresh/).length).toBeGreaterThanOrEqual(2))
    await waitFor(() => expect(dialog).toHaveTextContent('Set by maki'))
  },
}
export const Empty: Story = { parameters: { msw: [getJson(PATH, [])] }, play: async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), 'No changes recorded yet.') } }
export const Loading: Story = { parameters: { msw: [getHang(PATH)] } }
export const Failed: Story = {
  parameters: { msw: [getFail(PATH, 500)] },
  play: async ({ canvasElement }) => {
    const d = await dialogOf('Metadata history', canvasElement)
    await seeText(d, "Couldn't load the metadata history"); await seeRole(d, 'button', 'Retry'); await noText(d, 'No changes recorded yet.')
  },
}
