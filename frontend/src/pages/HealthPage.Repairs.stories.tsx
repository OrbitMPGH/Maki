import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import type { FileDetail } from '../api/health'
import {
  groupOperations,
  damagedIndexedDetail,
  groupRows,
  manyFailedDeletions,
  missingMovedDetail,
  missingWeakDetail,
  relinkDeleteDetail,
  sizeMismatchDetail,
  unlinkedNoSeries,
  unreadableDetail,
  unlinkedUnrecognized,
} from '../../.storybook/mocks/operations/health'
import { AfterSignIn } from '../../.storybook/AfterSignIn'
import HealthPage from './HealthPage'

const meta = {
  title: 'Pages/HealthPage/Repairs',
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [(Story) => <AfterSignIn><Story /></AfterSignIn>],
  parameters: { layout: 'fullscreen', router: { path: '/health', initialEntries: ['/health'] } },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

const tab = (name: string) => ({ router: { path: '/health', initialEntries: [`/health?tab=${name}`] } })
const fileDetail = (detail: FileDetail) => http.get(api('/health/files/:id'), () => HttpResponse.json(detail))
const emptyList = { items: [], total: 0 }
/** Rows on a full page, as HealthController pages them. */
const PAGE_ONE = 30

export const ReviewMissingArchive: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[3])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await expect(await within(dialog).findByText('File is gone from disk')).toBeVisible()
    await expect(await within(dialog).findByRole('button', { name: 'Download it again' })).toBeVisible()
    await expect(within(dialog).queryByRole('button', { name: 'Relink to this file' })).toBeNull()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Other actions' }))
    await waitFor(async () => expect(await within(dialog).findByRole('button', { name: 'Review record removal' })).toBeVisible())
  },
}

/** Clearing asks through ConfirmDialog and says what happens to the chapters; Cancel keeps the record. */
export const ReviewMissingClearRecord: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[3])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Clear the record' }))
    const confirm = await body.findByRole('dialog', { name: /^Clear the record for .+\?$/ })
    await expect(within(confirm).getByText(/still wanted, so automation may download them again\. This can't be undone\.$/)).toBeVisible()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: /^Clear the record for / })).toBeNull())
    await expect(within(dialog).getByText('File is gone from disk')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Clear the record' }))
    const again = await body.findByRole('dialog', { name: /^Clear the record for .+\?$/ })
    await userEvent.click(within(again).getByRole('button', { name: 'Clear the record' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

/** A failed clear closes the confirm, so the error under the panel is not hidden behind it. */
export const ReviewMissingClearRecordFails: Story = {
  parameters: {
    ...tab('files'),
    msw: [http.post(api('/health/deletions'), () => failWith(409, 'The file changed since it was read'))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[3])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Clear the record' }))
    const confirm = await body.findByRole('dialog', { name: /^Clear the record for .+\?$/ })
    await userEvent.click(within(confirm).getByRole('button', { name: 'Clear the record' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: /^Clear the record for / })).toBeNull())
    await expect(await within(dialog).findByText('The file changed since it was read')).toBeVisible()
  },
}

/** Escape on a panel's confirm closes only the confirm: Mantine listens for Escape once per open modal. */
export const ReviewEscapeClosesOnlyTheConfirm: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[3])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Clear the record' }))
    await body.findByRole('dialog', { name: /^Clear the record for .+\?$/ })
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: /^Clear the record for / })).toBeNull())
    await expect(body.getByRole('dialog', { name: 'Review archive' })).toBeVisible()
    // With the confirm gone, Escape closes the review as before.
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

/** The folder was renamed: the same chapter sits at a new path, and one click points the record there. */
export const ReviewMissingFoundElsewhere: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(missingMovedDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[3])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await expect(await within(dialog).findByText('Same pages; only the metadata changed')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Relink to this file' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

/** A match on the name alone asks for a look before it relinks. */
export const ReviewMissingNameOnly: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(missingWeakDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[3])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await expect(await within(dialog).findByText('Possible match')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Relink to this file' }))
    const confirm = await body.findByRole('dialog', { name: /^Relink .+ to this file\?$/ })
    await expect(within(confirm).getByText(/Only the name matches, so open the file/)).toBeVisible()
    // Relinking removes nothing, so the step keeps the accent rather than the destructive red.
    await expect(confirm.querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default')
    await expect(within(confirm).getByRole('button', { name: /^Relink / })).toBeVisible()
  },
}

/** Indexed only: the panel says it reads the file in full before downloading anything. */
export const ReviewDamagedIndexedOnly: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(damagedIndexedDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await expect(await within(dialog).findByText(/has only been indexed. It is read in full first/)).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Get a new copy' }))
    await expect(await body.findByRole('dialog', { name: 'Review operation' })).toBeVisible()
  },
}

/** Changed outside Maki: the fix is the record, not the file. */
export const ReviewSizeMismatch: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(sizeMismatchDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await expect(await within(dialog).findByText('File changed outside Maki')).toBeVisible()
    await expect(within(dialog).queryByRole('button', { name: 'Download candidate for review' })).toBeNull()
    const update = await within(dialog).findByRole('button', { name: 'Update the record' })
    await userEvent.click(update)
    await waitFor(() => expect(update).toBeEnabled())
  },
}

export const ReviewUnreadable: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(unreadableDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review archive' })
    await expect(await within(dialog).findByText('Maki cannot open this file')).toBeVisible()
    await expect(await within(dialog).findByText(/the drive or share it is on is mounted/)).toBeVisible()
    await waitFor(async () => expect((await within(dialog).findAllByRole('button', { name: 'Rescan' }))[0]).toBeVisible())
  },
}

export const ReviewUnlinkedWithoutSeries: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(unlinkedNoSeries)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[1])
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText(/not inside any series folder in its root/)).toBeVisible())
  },
}

export const ReviewUnrecognizedName: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(unlinkedUnrecognized)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[1])
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText(/carries no chapter or volume number/)).toBeVisible())
  },
}

export const ReviewLoadFailed: Story = {
  parameters: { ...tab('files'), msw: [http.get(api('/health/files/:id'), () => failWith(404, 'That archive is no longer in the inventory'))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' }))[0])
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText('That archive is no longer in the inventory')).toBeVisible())
  },
}

export const RepairsTab: Story = {
  parameters: tab('repairs'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Lanterns Over Kasumi')).toBeVisible()
    await expect(await canvas.findByText('The Ninth Kitchen')).toBeVisible()
    await expect(await canvas.findByText('No source had a candidate for chapter 4')).toBeVisible()
  },
}

/** A hundred deletions that failed the same way, as a bulk delete leaves them: one group, however many pages of rows. */
export const RepairsManyFailures: Story = {
  parameters: {
    ...tab('repairs'),
    msw: [
      http.get(api('/health/operations'), () => HttpResponse.json(groupOperations(manyFailedDeletions))),
      http.get(api('/health/operations/group'), ({ request }) => {
        const url = new URL(request.url)
        return HttpResponse.json(
          groupRows(manyFailedDeletions, url.searchParams.get('key') ?? '', Number(url.searchParams.get('take') ?? 30)),
        )
      }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('100 deletions')).toBeVisible()
    await expect(await canvas.findByText('2 replacements')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Review' })).toHaveLength(2))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Details' })).toHaveLength(3))
    await expect(await canvas.findByRole('button', { name: 'Dismiss all' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 100 operations' }))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Details' })).toHaveLength(100))
  },
}

export const RepairsEmpty: Story = {
  parameters: { ...tab('repairs'), msw: [http.get(api('/health/operations'), () => HttpResponse.json(emptyList))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No repairs or deletions requested')).toBeVisible()
  },
}

/** The only row on page 2 was dismissed: the list goes back to page 1 instead of showing an empty page 2. */
export const RepairsLastPageEmptied: Story = {
  parameters: {
    ...tab('repairs'),
    msw: [
      http.get(api('/health/operations'), ({ request }) =>
        new URL(request.url).searchParams.get('page') === '2'
          ? HttpResponse.json({ items: [], total: PAGE_ONE })
          : HttpResponse.json({ ...groupOperations(manyFailedDeletions), total: PAGE_ONE + 1 }),
      ),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: '2' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: '1' })).toHaveAttribute('aria-current', 'page'))
    await expect(await canvas.findByText('100 deletions')).toBeVisible()
    await expect(canvas.queryByText('No repairs or deletions requested')).toBeNull()
  },
}

export const ReviewReplacement: Story = {
  parameters: tab('repairs'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' })).at(-1)!)
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review operation' })
    await expect(await within(dialog).findByText('Operation')).toBeVisible()
    const apply = await within(dialog).findByRole('button', { name: 'Apply replacement' })
    await waitFor(() => expect(apply).toBeDisabled())
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'I approve applying these replacement files.' }))
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: /Reset bookmarks and resume positions/ }))
    await waitFor(() => expect(apply).toBeEnabled())
  },
}

export const ReviewDeletion: Story = {
  parameters: tab('repairs'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' })).at(-2)!)
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review operation' })
    await waitFor(async () => expect(await within(dialog).findByText(/already gone from disk/)).toBeVisible())
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Cancel operation' })).toBeVisible())
  },
}

/** A deletion whose chapters move to an identical copy says so, instead of warning they lose their file. */
export const ReviewDeletionWithRelink: Story = {
  parameters: {
    ...tab('repairs'),
    msw: [http.get(api('/health/operations/:id'), () => HttpResponse.json(relinkDeleteDetail))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Review' })).at(-2)!)
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Review operation' })
    await expect(await within(dialog).findByText(/Ch\. 77–85 then read from the identical copy at/)).toBeVisible()
    await expect(within(dialog).queryByText(/Wanted chapters may be downloaded again/)).not.toBeInTheDocument()
  },
}

export const HistoryTab: Story = {
  parameters: tab('history'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Index scan 6 finished: 6200 files, 3 new findings')).toBeVisible()
    await expect(await canvas.findByText('Status change')).toBeVisible()
  },
}

/**
 * On a phone a long unbroken name wraps inside the row and the time goes under the message. A
 * transition to Disabled reads as a word, not the wire value.
 */
export const HistoryOnPhone: Story = {
  parameters: {
    ...tab('history'),
    viewport: { defaultViewport: 'mobile1' },
    msw: [
      http.get(api('/health/history'), () =>
        HttpResponse.json({
          items: [
            {
              id: 11,
              createdAt: new Date().toISOString(),
              kind: 'transition',
              status: 'error',
              from: 'healthy',
              message: 'The database names a migration this build does not know: 20261205093000_AddChapterFileConversionStateAndRetries',
            },
            {
              id: 12,
              createdAt: new Date().toISOString(),
              kind: 'transition',
              status: 'disabled',
              from: 'healthy',
              message: 'Scrobble sync is switched off',
            },
          ],
          total: 2,
        }),
      ),
    ],
  },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    const message = await canvas.findByText(/AddChapterFileConversionStateAndRetries/)
    const row = message.closest('.health-history-row') as HTMLElement
    await expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth)
    const time = row.querySelector('.health-history-time') as HTMLElement
    await expect(time.getBoundingClientRect().top).toBeGreaterThanOrEqual(message.getBoundingClientRect().bottom)
    await expect(await canvas.findByText('Disabled')).toBeVisible()
  },
}

export const HistoryEmpty: Story = {
  parameters: { ...tab('history'), msw: [http.get(api('/health/history'), () => HttpResponse.json(emptyList))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing in the history yet')).toBeVisible()
  },
}
