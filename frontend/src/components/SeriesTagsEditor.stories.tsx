import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failApi } from '../../.storybook/mocks/api'
import { seriesMsw } from '../../.storybook/mocks/series'
import { pastTheClaimWindow, toastsSaying } from '../../.storybook/mocks/toasts'
import { clickBtn, rolePlay, seeRole, seeText } from '../../.storybook/storyHelpers'
import { SeriesTagsEditor } from './SeriesTagsEditor'

const meta = { component: SeriesTagsEditor, tags: ['ai-generated'], args: { seriesId: 1, tagIds: [1, 2] }, parameters: { msw: seriesMsw() } } satisfies Meta<typeof SeriesTagsEditor>
export default meta
type Story = StoryObj<typeof meta>

export const WithTags: Story = { play: async ({ canvas }) => { await seeText(canvas, 'Favourites', 'Reading now'); await seeRole(canvas, 'button', 'Edit') } }
export const NoTags: Story = { args: { tagIds: [] }, play: rolePlay('button', '+ Add tags') }
export const Editing: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Edit')
    await seeText(canvas, 'Press Enter to create a new tag')
    await waitFor(() => expect(canvas.getByLabelText('Your tags')).toHaveFocus())
  },
}
export const CreatesNewTag: Story = {
  parameters: { msw: seriesMsw(http.put(api('/series/:id/tags'), async () => { await delay(20); return HttpResponse.json({ tagIds: [1, 2, 99] }) })) },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Edit')
    await userEvent.type(await canvas.findByLabelText('Your tags'), 'Needs a re-read{Enter}')
    await waitFor(() => expect(canvas.getByRole('heading', { name: 'Your tags' })).toBeVisible())
  },
}
export const SaveFails: Story = {
  parameters: { msw: seriesMsw(failApi('put', '/series/:id/tags', 500, 'Could not save')) },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Edit')
    await userEvent.type(await canvas.findByLabelText('Your tags'), 'Weekend binge{Enter}')
    await seeText(canvas, 'Failed to update tags: Could not save')
    await pastTheClaimWindow()
    await expect(toastsSaying('Could not save')).toHaveLength(0)
  },
}
