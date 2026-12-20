import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getJson, putJson, spyJson } from '../../.storybook/mocks/api'
import { bodyOf, calledWith, clickBtn } from '../../.storybook/storyHelpers'
import type { GlobalScanlationGroups, ScanlationGroupLists, SeriesScanlationGroups } from '../api/scanlationGroups'
import { GlobalScanlationGroupsModal, SeriesScanlationGroupsModal } from './ScanlationGroupsModal'

const grp = (name: string, chapters: number, mainGroup = false, machineTranslation = false) => ({ name, chapters, preferred: false, mainGroup, machineTranslation })
const globalGroups: GlobalScanlationGroups = {
  preferred: ['Tidewater Scans'], blocked: ['Rushjob TL'],
  seen: [{ name: 'Tidewater Scans', chapters: 412 }, { name: 'Night Owl TL', chapters: 188 }, { name: 'Rushjob TL', chapters: 61 }, { name: 'Paper Lantern', chapters: 23 }],
}
const seriesGroups: SeriesScanlationGroups = {
  preferred: [], blocked: [], global: { preferred: ['Tidewater Scans'], blocked: ['Rushjob TL'] },
  seen: [{ name: 'Night Owl TL', chapters: 54 }, { name: 'Tidewater Scans', chapters: 40 }, { name: 'Paper Lantern', chapters: 6 }], sources: ['MangaDex'],
  unreachable: [], taken: { groups: [grp('Night Owl TL', 54, true), grp('Paper Lantern', 2)], kept: 0, incomplete: 0, machine: 0 },
}
const saved = fn()
const inputLabelled = async (label: string) => (await bodyOf().findAllByLabelText(label)).find((e: HTMLElement) => e.tagName === 'INPUT')!
const meta = {
  component: GlobalScanlationGroupsModal, tags: ['ai-generated'], args: { opened: true, onClose: fn() },
  parameters: { msw: [getJson('/scanlationgroups', globalGroups), spyJson<ScanlationGroupLists>('put', '/scanlationgroups', (b) => saved(b))] },
} satisfies Meta<typeof GlobalScanlationGroupsModal>
export default meta
type Story = StoryObj<typeof meta>
type SeriesStory = StoryObj<typeof SeriesScanlationGroupsModal>
const seriesStory = (seriesId: number, body: SeriesScanlationGroups, extra: Partial<SeriesStory> = {}): SeriesStory => ({
  render: (args) => <SeriesScanlationGroupsModal {...args} />, args: { seriesId, opened: true, onClose: fn(), ...extra.args },
  parameters: { msw: [getJson(`/scanlationgroups/series/${seriesId}`, body), putJson(`/scanlationgroups/series/${seriesId}`)] }, play: extra.play,
})
export const Global: Story = {
  play: async () => { const d = bodyOf(); await expect(await d.findByText('Tidewater Scans')).toBeInTheDocument(); await expect(await d.findByText('Rushjob TL')).toBeInTheDocument() },
}
export const AddAndReorder: Story = {
  play: async ({ userEvent }) => {
    saved.mockClear()
    const d = bodyOf()
    await userEvent.type(await inputLabelled('Add a preferred group'), 'Night Owl TL{Enter}')
    await clickBtn(d, userEvent, 'Move Night Owl TL up')
    await userEvent.click(d.getByRole('button', { name: 'Save' }))
    await calledWith(saved, { preferred: ['Night Owl TL', 'Tidewater Scans'], blocked: ['Rushjob TL'] })
  },
}
export const Series = seriesStory(7, seriesGroups, {
  args: { seriesId: 7, opened: true, onClose: fn(), onSaved: fn() },
  play: async ({ args, userEvent }) => {
    const d = bodyOf()
    await expect(await d.findByText(/the global order applies: Tidewater Scans/)).toBeInTheDocument()
    await expect(d.getByText(/Also blocked everywhere: Rushjob TL/)).toBeInTheDocument()
    await userEvent.type(await inputLabelled('Block a group'), 'Paper Lantern{Enter}')
    await userEvent.click(d.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onSaved).toHaveBeenCalled())
  },
})
export const SeriesOverview = seriesStory(9, {
  preferred: [], blocked: [], global: { preferred: [], blocked: [] },
  seen: [{ name: 'Night Owl TL', chapters: 186 }, { name: 'Quickdraw Scans', chapters: 41 }, { name: 'Neural Lens MTL', chapters: 12, machineTranslation: true }, { name: 'Paper Lantern', chapters: 4 }],
  sources: ['MangaDex'], unreachable: [],
  taken: { groups: [grp('Night Owl TL', 186, true), grp('Quickdraw Scans', 9), grp('Neural Lens MTL', 2, false, true)], kept: 14, incomplete: 3, machine: 10 },
}, {
  play: async () => { const d = bodyOf(); await expect(await d.findByText('Taken now')).toBeInTheDocument(); await expect(d.getByText('Main group')).toBeInTheDocument() },
})
export const SeriesSourceUnreachable = seriesStory(8, { ...seriesGroups, seen: [], unreachable: ['MangaDex'], taken: { groups: [], kept: 0, incomplete: 0, machine: 0 } }, {
  play: async () => { await expect(await bodyOf().findByText(/Could not read the groups on MangaDex/)).toBeInTheDocument() },
})
