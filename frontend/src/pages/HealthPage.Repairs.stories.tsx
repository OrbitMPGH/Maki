import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failApi, getFail, getJson } from '../../.storybook/mocks/api'
import type { FileDetail } from '../api/health'
import { damagedIndexedDetail, groupOperations, groupRows, manyFailedDeletions, missingMovedDetail, missingWeakDetail, relinkDeleteDetail, sizeMismatchDetail, unlinkedNoSeries, unlinkedUnrecognized, unreadableDetail } from '../../.storybook/mocks/operations/health'
import { bodyOf, clickBtn, clickRole, dialogOf, isDisabled, isEnabled, noRole, noText, openDialog, phoneViewport, route, seeRole, seeText, textPlay, withAfterSignIn, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import HealthPage from './HealthPage'

const meta = {
  title: 'Pages/HealthPage/Repairs',
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [withAfterSignIn],
  parameters: { layout: 'fullscreen', ...route('/health', ['/health']) },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

const tab = (name: string) => route('/health', [`/health?tab=${name}`])
const fileReview = (detail: FileDetail) => ({ ...tab('files'), msw: [getJson('/health/files/:id', detail)] })
const emptyList = { items: [], total: 0 }
const PAGE_ONE = 30
const openReview = async (canvas: Scope, user: ClickUser, el: HTMLElement, idx = 0, title = 'Review archive') => {
  await user.click((await canvas.findAllByRole('button', { name: 'Review' })).at(idx)!)
  return dialogOf(title, el)
}
const reviewTextStory = (idx: number, parameters: Story['parameters'], text: string | RegExp): Story => ({
  parameters,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[idx])
    await waitFor(async () => expect(await bodyOf(canvasElement).findByText(text)).toBeVisible())
  },
})

export const ReviewMissingArchive: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 3)
    await seeText(dialog, 'File is gone from disk')
    await seeRole(dialog, 'button', 'Download it again')
    await noRole(dialog, 'button', 'Relink to this file')
    await clickBtn(dialog, userEvent, 'Other actions')
    await waitFor(async () => expect(await dialog.findByRole('button', { name: 'Review record removal' })).toBeVisible())
  },
}

export const ReviewMissingClearRecord: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 3)
    const body = bodyOf(canvasElement)
    const confirm = await openDialog(dialog, userEvent, 'Clear the record', /^Clear the record for .+\?$/, canvasElement)
    await expect(confirm.getByText(/still wanted, so automation may download them again\. This can't be undone\.$/)).toBeVisible()
    await clickBtn(confirm, userEvent, 'Cancel')
    await waitFor(() => expect(body.queryByRole('dialog', { name: /^Clear the record for / })).toBeNull())
    await expect(dialog.getByText('File is gone from disk')).toBeVisible()
    const again = await openDialog(dialog, userEvent, 'Clear the record', /^Clear the record for .+\?$/, canvasElement)
    await clickBtn(again, userEvent, 'Clear the record')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

export const ReviewMissingClearRecordFails: Story = {
  parameters: { ...tab('files'), msw: [failApi('post', '/health/deletions', 409, 'The file changed since it was read')] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 3)
    const confirm = await openDialog(dialog, userEvent, 'Clear the record', /^Clear the record for .+\?$/, canvasElement)
    await clickBtn(confirm, userEvent, 'Clear the record')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: /^Clear the record for / })).toBeNull())
    await seeText(dialog, 'The file changed since it was read')
  },
}

export const ReviewEscapeClosesOnlyTheConfirm: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 3)
    const body = bodyOf(canvasElement)
    await openDialog(dialog, userEvent, 'Clear the record', /^Clear the record for .+\?$/, canvasElement)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: /^Clear the record for / })).toBeNull())
    await expect(body.getByRole('dialog', { name: 'Review archive' })).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

export const ReviewMissingFoundElsewhere: Story = {
  parameters: fileReview(missingMovedDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 3)
    await seeText(dialog, 'Same pages; only the metadata changed')
    await clickBtn(dialog, userEvent, 'Relink to this file')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

export const ReviewMissingNameOnly: Story = {
  parameters: fileReview(missingWeakDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 3)
    await seeText(dialog, 'Possible match')
    await clickBtn(dialog, userEvent, 'Relink to this file')
    const confirmEl = await bodyOf(canvasElement).findByRole('dialog', { name: /^Relink .+ to this file\?$/ })
    const confirm = await dialogOf(/^Relink .+ to this file\?$/, canvasElement)
    await expect(confirm.getByText(/Only the name matches, so open the file/)).toBeVisible()
    await expect(confirmEl.querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default')
    await expect(confirm.getByRole('button', { name: /^Relink / })).toBeVisible()
  },
}

export const ReviewDamagedIndexedOnly: Story = {
  parameters: fileReview(damagedIndexedDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    await seeText(dialog, /has only been indexed. It is read in full first/)
    await clickBtn(dialog, userEvent, 'Get a new copy')
    await seeRole(bodyOf(canvasElement), 'dialog', 'Review operation')
  },
}

export const ReviewSizeMismatch: Story = {
  parameters: fileReview(sizeMismatchDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    await seeText(dialog, 'File changed outside Maki')
    await noRole(dialog, 'button', 'Download candidate for review')
    const update = await clickBtn(dialog, userEvent, 'Update the record')
    await waitFor(() => expect(update).toBeEnabled())
  },
}

export const ReviewUnreadable: Story = {
  parameters: fileReview(unreadableDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    await seeText(dialog, 'Maki cannot open this file', /the drive or share it is on is mounted/)
    await waitFor(async () => expect((await dialog.findAllByRole('button', { name: 'Rescan' }))[0]).toBeVisible())
  },
}

export const ReviewUnlinkedWithoutSeries: Story = reviewTextStory(1, fileReview(unlinkedNoSeries), /not inside any series folder in its root/)
export const ReviewUnrecognizedName: Story = reviewTextStory(1, fileReview(unlinkedUnrecognized), /carries no chapter or volume number/)
export const ReviewLoadFailed: Story = reviewTextStory(0, { ...tab('files'), msw: [getFail('/health/files/:id', 404, 'That archive is no longer in the inventory')] }, 'That archive is no longer in the inventory')
export const RepairsTab: Story = { parameters: tab('repairs'), play: textPlay('Lanterns Over Kasumi', 'The Ninth Kitchen', 'No source had a candidate for chapter 4') }
export const RepairsEmpty: Story = { parameters: { ...tab('repairs'), msw: [getJson('/health/operations', emptyList)] }, play: textPlay('No repairs or deletions requested') }
export const HistoryTab: Story = { parameters: tab('history'), play: textPlay('Index scan 6 finished: 6200 files, 3 new findings', 'Status change') }
export const HistoryEmpty: Story = { parameters: { ...tab('history'), msw: [getJson('/health/history', emptyList)] }, play: textPlay('Nothing in the history yet') }

export const RepairsManyFailures: Story = {
  parameters: {
    ...tab('repairs'),
    msw: [
      getJson('/health/operations', groupOperations(manyFailedDeletions)),
      http.get(api('/health/operations/group'), ({ request }) => {
        const url = new URL(request.url)
        return HttpResponse.json(groupRows(manyFailedDeletions, url.searchParams.get('key') ?? '', Number(url.searchParams.get('take') ?? 30)))
      }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '100 deletions', '2 replacements')
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Review' })).toHaveLength(2))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Details' })).toHaveLength(3))
    await seeRole(canvas, 'button', 'Dismiss all')
    await clickBtn(canvas, userEvent, 'Show all 100 operations')
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Details' })).toHaveLength(100))
  },
}

export const RepairsLastPageEmptied: Story = {
  parameters: {
    ...tab('repairs'),
    msw: [http.get(api('/health/operations'), ({ request }) =>
      new URL(request.url).searchParams.get('page') === '2'
        ? HttpResponse.json({ items: [], total: PAGE_ONE })
        : HttpResponse.json({ ...groupOperations(manyFailedDeletions), total: PAGE_ONE + 1 }),
    )],
  },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, '2')
    await waitFor(() => expect(canvas.getByRole('button', { name: '1' })).toHaveAttribute('aria-current', 'page'))
    await seeText(canvas, '100 deletions')
    await noText(canvas, 'No repairs or deletions requested')
  },
}

export const ReviewReplacement: Story = {
  parameters: tab('repairs'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, -1, 'Review operation')
    await seeText(dialog, 'Operation')
    await isDisabled(dialog, 'button', 'Apply replacement')
    await clickRole(dialog, userEvent, 'checkbox', 'I approve applying these replacement files.')
    await clickRole(dialog, userEvent, 'checkbox', /Reset bookmarks and resume positions/)
    await isEnabled(dialog, 'button', 'Apply replacement')
  },
}

export const ReviewDeletion: Story = {
  parameters: tab('repairs'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, -2, 'Review operation')
    await waitFor(async () => expect(await dialog.findByText(/already gone from disk/)).toBeVisible())
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Cancel operation' })).toBeVisible())
  },
}

export const ReviewDeletionWithRelink: Story = {
  parameters: { ...tab('repairs'), msw: [getJson('/health/operations/:id', relinkDeleteDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, -2, 'Review operation')
    await seeText(dialog, /Ch\. 77–85 then read from the identical copy at/)
    await expect(dialog.queryByText(/Wanted chapters may be downloaded again/)).not.toBeInTheDocument()
  },
}

export const HistoryOnPhone: Story = {
  parameters: {
    ...tab('history'),
    ...phoneViewport.parameters,
    msw: [
      getJson('/health/history', {
        items: [
          { id: 11, createdAt: new Date().toISOString(), kind: 'transition', status: 'error', from: 'healthy', message: 'The database names a migration this build does not know: 20261205093000_AddChapterFileConversionStateAndRetries' },
          { id: 12, createdAt: new Date().toISOString(), kind: 'transition', status: 'disabled', from: 'healthy', message: 'Scrobble sync is switched off' },
        ],
        total: 2,
      }),
    ],
  },
  globals: phoneViewport.globals,
  play: async ({ canvas }) => {
    const message = await canvas.findByText(/AddChapterFileConversionStateAndRetries/)
    const row = message.closest('.health-history-row') as HTMLElement
    await expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth)
    const time = row.querySelector('.health-history-time') as HTMLElement
    await expect(time.getBoundingClientRect().top).toBeGreaterThanOrEqual(message.getBoundingClientRect().bottom)
    await seeText(canvas, 'Disabled')
  },
}
