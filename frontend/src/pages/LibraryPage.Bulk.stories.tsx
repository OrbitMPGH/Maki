import { useLocation } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { getJson, spyJson } from '../../.storybook/mocks/api'
import { bulkJobHandlers, libraryHandlers, savedFilters, seedLibraryPrefs } from '../../.storybook/mocks/library'
import { bodyOf, calledWith, clickBtn, clickRole, clickText, dialogOf, isDisabled, isEnabled, openDialog, route, seeRole, seeText, textPlay, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import LibraryPage from './LibraryPage'

const meta = {
  title: 'Pages/LibraryPage/Bulk',
  component: LibraryPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/library'), msw: libraryHandlers },
  beforeEach: () => seedLibraryPrefs(),
} satisfies Meta<typeof LibraryPage>

export default meta
type Story = StoryObj<typeof meta>
type Ctx = Parameters<NonNullable<Story['play']>>[0]

const withMsw = (...h: typeof libraryHandlers) => ({ msw: [...h, ...libraryHandlers] })
const enterSelectMode = async (c: Scope, u: ClickUser, waitTitle = /Lanterns Over Kasumi/) => {
  await c.findByRole('link', { name: waitTitle })
  await clickBtn(c, u, /^select$/i)
}
const pick = async (c: Scope, u: ClickUser, ...titles: string[]) => {
  for (const title of titles) {
    const name = new RegExp(title)
    await u.click(c.queryByRole('checkbox', { name }) ?? (await c.findByRole('link', { name })))
  }
}
const bulkStory = (titles: string[], fnPlay: (ctx: Ctx) => Promise<void>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra,
  play: async (ctx) => { await enterSelectMode(ctx.canvas, ctx.userEvent); await pick(ctx.canvas, ctx.userEvent, ...titles); await fnPlay(ctx) },
})
const openFilterOption = async (c: Scope, el: HTMLElement, u: ClickUser, filter: string, item: string) => {
  await clickBtn(c, u, `Options for ${filter}`)
  await clickRole(bodyOf(el), u, 'menuitem', item)
}
const openMoreDialog = async (c: Scope, el: HTMLElement, u: ClickUser, item: string, title: string) => {
  await clickBtn(c, u, /^more$/i)
  await clickRole(bodyOf(el), u, 'menuitem', item)
  return dialogOf(title, el)
}

const onSaveFilter = fn()
const onDefaultFilter = fn()
const onReorderFilters = fn()
const onRenameFilter = fn()
const onBulkTag = fn()

export const SaveFilterDialog: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Hiatus' } }),
  parameters: withMsw(spyJson<{ name: string }>('post', '/library/filters', (p) => onSaveFilter(p), (p) => ({ id: 99, name: p.name, spec: {}, sortOrder: 3, isDefault: false }))),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDialog(canvas, userEvent, 'Save filter', 'Save this filter', canvasElement)
    await userEvent.type(await d.findByLabelText('Name'), 'On hiatus')
    await clickBtn(d, userEvent, 'Save')
    await calledWith(onSaveFilter, expect.objectContaining({ name: 'On hiatus' }))
  },
}

export const DeleteSavedFilter: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openFilterOption(canvas, canvasElement, userEvent, 'Ongoing and behind', 'Delete')
    await seeText(bodyOf(canvasElement), /Deleted saved filter Ongoing and behind/)
    await seeRole(bodyOf(canvasElement), 'button', 'Undo')
  },
}

export const RenameSavedFilter: Story = {
  parameters: withMsw(spyJson<{ name: string; spec: object }>(
    'put', '/library/filters/:id',
    (p, params) => onRenameFilter({ id: Number(params.id), name: p.name }),
    (p) => ({ id: 2, name: p.name, spec: p.spec, sortOrder: 0, isDefault: false }),
  )),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openFilterOption(canvas, canvasElement, userEvent, 'Favourites', 'Rename')
    const d = await dialogOf('Rename saved filter', canvasElement)
    const input = await d.findByLabelText('Name')
    await userEvent.clear(input)
    await userEvent.type(input, 'Keepers')
    await clickBtn(d, userEvent, 'Save')
    await calledWith(onRenameFilter, { id: 2, name: 'Keepers' })
  },
}

export const SavedFilterAsDefault: Story = {
  parameters: withMsw(spyJson<{ isDefault: boolean }>(
    'put', '/library/filters/:id/default',
    (p, params) => onDefaultFilter({ id: Number(params.id), isDefault: p.isDefault }),
    (p) => ({ ...savedFilters[1], isDefault: p.isDefault }),
  )),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openFilterOption(canvas, canvasElement, userEvent, 'Favourites', 'Open the Library with this')
    await calledWith(onDefaultFilter, { id: 2, isDefault: true })
  },
}

function LocationProbe() {
  const { search } = useLocation()
  return <output data-testid="location" hidden>{search}</output>
}

export const ViewWritesTheLink: Story = {
  decorators: [(Story) => (<><LocationProbe /><Story /></>)],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Ongoing and behind')
    const probe = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')
    for (const part of ['status=Ongoing', 'completeness=behind', 'sort=incomplete']) await waitFor(() => expect(probe()?.textContent).toContain(part))
    await clickBtn(canvas, userEvent, 'Clear')
    await waitFor(() => expect(probe()?.textContent).toBe(''))
  },
}

export const ViewFromTheLink: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Hiatus' } }),
  parameters: route('/library?status=Completed&sort=title&sortDir=desc&bogus=1'),
  play: async ({ canvas, canvasElement }) => {
    await seeText(canvas, '4 of 14')
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).not.toBeNull())
  },
}

export const UnusableLinkParamsAreIgnored: Story = {
  parameters: route('/library?sort=bogus&status=&tagIds=x&readMin=80&readMax=20&yearMin=abc'),
  play: async ({ canvas }) => { await seeRole(canvas, 'link', /Lanterns Over Kasumi/); expect(canvas.queryByText(/ of 14$/)).toBeNull() },
}

export const DefaultSavedFilterApplies: Story = {
  parameters: withMsw(getJson('/library/filters', savedFilters.map((f) => ({ ...f, isDefault: f.id === 1 })))),
  play: textPlay('5 of 14'),
}

export const ReorderSavedFilters: Story = {
  parameters: withMsw(spyJson<{ ids: number[] }>('put', '/library/filters/order', (p) => onReorderFilters(p.ids), savedFilters)),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openFilterOption(canvas, canvasElement, userEvent, 'Favourites', 'Move earlier')
    await calledWith(onReorderFilters, [2, 1, 3])
  },
}

export const NoSavedFilters: Story = {
  parameters: withMsw(getJson('/library/filters', [])),
  play: async ({ canvas }) => { await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ }); await expect(canvas.queryByText('Saved filters')).not.toBeInTheDocument() },
}

export const SelectMode: Story = {
  play: async ({ canvas, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await seeText(canvas, '0 selected')
    await isDisabled(canvas, 'button', 'Tags')
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'Snowfield Letters')
    await seeText(canvas, '2 selected')
    await isEnabled(canvas, 'button', 'Tags')
    await clickBtn(canvas, userEvent, 'Select all')
    await seeText(canvas, '14 selected')
    await clickBtn(canvas, userEvent, 'Clear all')
    await seeText(canvas, '0 selected')
  },
}

export const SelectRangeWithShift: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await waitFor(() => expect(canvasElement.querySelectorAll('.cover-card').length).toBeGreaterThan(5))
    const cards = () => [...canvasElement.querySelectorAll<HTMLElement>('.cover-card')]
    await userEvent.click(cards()[1])
    await seeText(canvas, '1 selected')
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(cards()[4])
    await userEvent.keyboard('{/Shift}')
    await seeText(canvas, '4 selected')
    await waitFor(() => expect(cards().slice(1, 5).every((c) => c.getAttribute('aria-checked') === 'true')).toBe(true))
    await waitFor(() => expect(cards()[0]).toHaveAttribute('aria-checked', 'false'))
  },
}

export const SelectModeList: Story = bulkStory(['Paper Moon Detective'], async ({ canvas }) => { await seeText(canvas, '1 selected') }, { beforeEach: () => seedLibraryPrefs({ view: 'list' }) })

export const SelectFiltered: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Completed' } }),
  play: async ({ canvas, userEvent }) => {
    await enterSelectMode(canvas, userEvent, /The Ninth Kitchen/)
    await clickBtn(canvas, userEvent, 'Select filtered')
    await seeText(canvas, '4 selected')
  },
}

export const ReaderSelectMode: Story = bulkStory(['Lanterns Over Kasumi'], async ({ canvas }) => {
  await expect(canvas.queryByRole('button', { name: 'Tags' })).not.toBeInTheDocument()
  await expect(canvas.queryByRole('button', { name: 'Remove' })).not.toBeInTheDocument()
  await isEnabled(canvas, 'button', 'Notifications')
}, { parameters: { auth: 'reader' } })

export const BulkTagDialog: Story = bulkStory(['Lanterns Over Kasumi', 'The Ninth Kitchen'], async ({ canvas, canvasElement, userEvent }) => {
  const d = await openDialog(canvas, userEvent, 'Tags', 'Tag 2 series', canvasElement)
  await userEvent.click(await d.findByLabelText('Add'))
  await clickRole(bodyOf(canvasElement), userEvent, 'option', /^To re-read/)
  await clickBtn(d, userEvent, 'Apply')
  await calledWith(onBulkTag, { seriesIds: [1, 2], add: [2], remove: [] })
  await seeText(bodyOf(canvasElement), 'Tagged 2 series')
}, { parameters: withMsw(spyJson('post', '/tags/bulk', (b) => onBulkTag(b), { updated: 2 })) })

export const BulkRemoveDialog: Story = bulkStory(['Bluefin Boys'], async ({ canvas, canvasElement, userEvent }) => {
  const d = await openDialog(canvas, userEvent, 'Remove', 'Remove 1 series?', canvasElement)
  await clickRole(d, userEvent, 'checkbox', 'Also delete files on disk')
  await seeText(d, /recycle bin for 14 days/)
})

export const BulkRemoveRuns: Story = bulkStory(['Bluefin Boys', 'Under the Willow Gate'], async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(await openDialog(canvas, userEvent, 'Remove', 'Remove 2 series?', canvasElement), userEvent, 'Remove 2 series')
  await seeText(bodyOf(canvasElement), /Remove: 2\/2 succeeded/)
})

export const BulkMonitoringDialog: Story = bulkStory(['Clockwork Tea House'], async ({ canvas, canvasElement, userEvent }) => {
  const d = await openDialog(canvas, userEvent, 'Monitoring', 'Set monitoring for 1 series', canvasElement)
  await clickText(d, userEvent, 'Smart')
  await clickBtn(d, userEvent, 'Apply')
  await seeText(bodyOf(canvasElement), /Set monitoring: 1\/1 succeeded/)
})

const bulkSearch = (toast: RegExp, extra?: Omit<Story, 'play'>) =>
  bulkStory(['Iron Petal Academy', 'Ashen Crown Regression'], async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Search missing')
    await seeText(bodyOf(canvasElement), toast)
  }, extra)

export const BulkSearchMissing: Story = bulkSearch(/Search missing: 2\/2 succeeded/)
export const BulkSearchMissingPartlyFails: Story = bulkSearch(/Search missing: 1\/2 succeeded, first error/, {
  parameters: withMsw(...bulkJobHandlers((id) => (id === 3 ? 'A download for this series is already running' : null))),
})

export const BulkAutoMatchDialog: Story = bulkStory(['Bluefin Boys', 'Grave Robber of the Seventh Hall', 'Neon Shrine Maiden'], async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(await openMoreDialog(canvas, canvasElement, userEvent, 'Auto-match', 'Auto-match sources for 3 series'), userEvent, 'Auto-match')
  await seeText(bodyOf(canvasElement), 'Auto-matching 3 series in the background.')
})

export const BulkQualityProfileDialog: Story = bulkStory(['Snowfield Letters'], async ({ canvas, canvasElement, userEvent }) => {
  const d = await openMoreDialog(canvas, canvasElement, userEvent, 'Quality profile', 'Set quality profile for 1 series')
  const official = await d.findByRole('radio', { name: /^Official first/ })
  await expect(within(official).getByText(/Prefers official and volume releases/)).toBeVisible()
  await userEvent.click(official)
  await waitFor(() => expect(official).toHaveAttribute('aria-checked', 'true'))
  await clickBtn(d, userEvent, 'Apply')
  await seeText(bodyOf(canvasElement), 'Quality profile set for 1 series')
})

export const BulkNotificationsDialog: Story = bulkStory(['Snowfield Letters', 'Summer at Shiokaze Station'], async ({ canvas, canvasElement, userEvent }) => {
  await seeRole(await openMoreDialog(canvas, canvasElement, userEvent, 'Notifications', 'Set notifications for 2 series'), 'radiogroup', 'Notifications')
})

export const BulkMoveDialog: Story = bulkStory(['Iron Petal Academy'], async ({ canvas, canvasElement, userEvent }) => {
  const d = await openMoreDialog(canvas, canvasElement, userEvent, 'Move', 'Move 1 series')
  await isDisabled(d, 'button', 'Move')
  await clickRole(d, userEvent, 'combobox', 'Destination root folder')
  await clickRole(bodyOf(canvasElement), userEvent, 'option', '/library/manhwa')
  await isEnabled(d, 'button', 'Move')
})
