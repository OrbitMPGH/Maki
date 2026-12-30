import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { seriesMsw } from '../../.storybook/mocks/series'
import { pastTheClaimWindow, toastsSaying } from '../../.storybook/mocks/toasts'
import { SeriesTagsEditor } from './SeriesTagsEditor'

const meta = {
  component: SeriesTagsEditor,
  tags: ['ai-generated'],
  args: { seriesId: 1, tagIds: [1, 2] },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof SeriesTagsEditor>

export default meta
type Story = StoryObj<typeof meta>

export const WithTags: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Favourites')).toBeVisible()
    await expect(await canvas.findByText('Reading now')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Edit' })).toBeVisible()
  },
}

export const NoTags: Story = {
  args: { tagIds: [] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: '+ Add tags' })).toBeVisible()
  },
}

export const Editing: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Edit' }))
    await expect(await canvas.findByText('Press Enter to create a new tag')).toBeVisible()
    await waitFor(() => expect(canvas.getByLabelText('Your tags')).toHaveFocus())
  },
}

export const CreatesNewTag: Story = {
  parameters: {
    msw: seriesMsw(
      http.put(api('/series/:id/tags'), async () => {
        await delay(20)
        return HttpResponse.json({ tagIds: [1, 2, 99] })
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Edit' }))
    await userEvent.type(await canvas.findByLabelText('Your tags'), 'Needs a re-read{Enter}')
    // The input disables while saving, which blurs it and drops back to the chip view.
    await waitFor(() => expect(canvas.getByRole('heading', { name: 'Your tags' })).toBeVisible())
  },
}

export const SaveFails: Story = {
  parameters: {
    msw: seriesMsw(http.put(api('/series/:id/tags'), () => failWith(500, 'Could not save'))),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Edit' }))
    await userEvent.type(await canvas.findByLabelText('Your tags'), 'Weekend binge{Enter}')
    // The reason stays under the tags, and is said once rather than also as a toast.
    await expect(await canvas.findByText('Failed to update tags: Could not save')).toBeVisible()
    await pastTheClaimWindow()
    await expect(toastsSaying('Could not save')).toHaveLength(0)
  },
}

export const ReaderSeesTagsOnly: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Favourites')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Edit' })).toBeNull()
  },
}

/** A permission taken away while the page is open: the server refuses without a body, and the text still says why. */
export const RefusedWithoutAPermission: Story = {
  parameters: {
    msw: seriesMsw(http.put(api('/series/:id/tags'), () => new HttpResponse(null, { status: 403 }))),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Edit' }))
    await userEvent.type(await canvas.findByLabelText('Your tags'), 'Weekend binge{Enter}')
    await expect(await canvas.findByText('Failed to update tags: Your account is not allowed to do this.')).toBeVisible()
  },
}
