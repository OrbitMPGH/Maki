import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../../.storybook/mocks/api'
import { onPhone, swipeDown } from '../../../.storybook/phone'
import { seriesDto, seriesMsw } from '../../../.storybook/mocks/series'
import { EditMetadataModal, MetadataLock } from './EditMetadataModal'

const meta = {
  component: EditMetadataModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn(), series: seriesDto(1) },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof EditMetadataModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body).findByRole('dialog')

export const Default: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(within(dialog).getByRole('textbox', { name: /^title/i })).toHaveValue('Lanterns Over Kasumi'))
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled())
  },
}

export const EditingTitleEnablesSave: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const title = await within(dialog).findByRole('textbox', { name: /^title/i })
    await userEvent.clear(title)
    await userEvent.type(title, 'Lanterns over Kasumi Valley')
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Save' })).toBeEnabled())
  },
}

export const SaveWritesAndCloses: Story = {
  args: { onClose: fn() },
  parameters: {
    msw: seriesMsw(
      http.put(api('/series/:id/metadata'), () => HttpResponse.json({ lockedFields: ['title'], refreshed: true, coverRestored: false })),
    ),
  },
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const title = await within(dialog).findByRole('textbox', { name: /^title/i })
    await userEvent.type(title, ' II')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const SaveFails: Story = {
  parameters: { msw: seriesMsw(http.put(api('/series/:id/metadata'), () => failWith(400, 'Total chapters cannot be negative'))) },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.type(await within(dialog).findByRole('textbox', { name: /^title/i }), '!')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
  },
}

export const LockedFields: Story = {
  args: { series: seriesDto(1, { lockedFields: ['title', 'overview', 'genres', 'cover'] }) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(within(dialog).getAllByRole('button', { name: /reset to provider/i }).length).toBeGreaterThanOrEqual(2))
  },
}

export const ResetToProvider: Story = {
  args: { series: seriesDto(1, { lockedFields: ['title'] }) },
  parameters: {
    msw: seriesMsw(
      http.post(api('/series/:id/metadata/reset'), () => HttpResponse.json({ lockedFields: [], refreshed: true, coverRestored: false })),
    ),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click((await within(dialog).findAllByRole('button', { name: /reset to provider/i }))[0])
  },
}

export const EditingDetails: Story = {
  args: {
    series: seriesDto(1, {
      year: 2014,
      type: 'manga',
      contentRating: 'safe',
      authorStory: 'Aoi Haruno',
      altTitles: [{ title: 'カスミの灯', language: 'ja' }],
      lockedFields: ['year', 'authorStory'],
    }),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const year = await within(dialog).findByRole('textbox', { name: /year/i })
    await userEvent.clear(year)
    await userEvent.type(year, '2015')
    await userEvent.click(within(dialog).getByRole('button', { name: /add title/i }))
    await waitFor(() => expect(within(dialog).getAllByRole('textbox', { name: /alternative title/i })).toHaveLength(2))
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Save' })).toBeEnabled())
  },
}

export const RatingAboveTheEditorsLimit: Story = {
  args: { series: seriesDto(1, { contentRating: 'erotica' }) },
  parameters: { auth: 'reader' },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(within(dialog).getByText(/can't change its rating/i)).toBeVisible())
  },
}

export const CoverFromAChapterPage: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByLabelText('Chapter'))
    const options = await within(canvasElement.ownerDocument.body).findAllByRole('option')
    await userEvent.click(options[0])
    await waitFor(() => expect(within(dialog).getByRole('button', { name: /use this page/i })).toBeEnabled())
    await userEvent.click(within(dialog).getByRole('button', { name: /use this page/i }))
  },
}

export const CoverFromAUrlIsAdminOnly: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await within(dialog).findByText('Source cover')
    expect(within(dialog).queryByText('Image URL')).toBeNull()
  },
}

export const CoverFromAUrl: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByText('Image URL'))
    await userEvent.type(await within(dialog).findByRole('textbox', { name: /image url/i }), 'https://example.com/poster.jpg')
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Fetch' })).toBeEnabled())
  },
}

/** A swipe with typed text puts the sheet back and asks. */
export const SwipeKeepsWhatWasTyped: Story = {
  args: { onClose: fn() },
  globals: onPhone().globals,
  parameters: onPhone().parameters,
  play: async ({ args, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const sheet = await body.findByRole('dialog')
    const title = await within(sheet).findByRole('textbox', { name: /^title/i })
    await userEvent.type(title, ' II')
    swipeDown(sheet.querySelector('.sheet-grip')!, 600)
    await body.findByRole('dialog', { name: /^Discard/ })
    await waitFor(() => expect(sheet.style.translate).toBe(''))
    await userEvent.click(body.getByRole('button', { name: 'Keep editing' }))
    await waitFor(() => expect(title).toHaveFocus())
    await expect(title).toHaveValue('Lanterns Over Kasumi II')
    await expect(args.onClose).not.toHaveBeenCalled()
  },
}

export const Closed: Story = {
  args: { opened: false },
}

export const LockIcon: StoryObj<typeof MetadataLock> = {
  render: () => <MetadataLock size={20} />,
}
