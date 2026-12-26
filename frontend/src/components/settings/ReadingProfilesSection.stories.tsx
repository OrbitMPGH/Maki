import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import { ReadingProfilesSection } from './ReadingProfilesSection'
import { DEFAULT_PREFS } from '../../pages/reader/prefs'

const meta = {
  component: ReadingProfilesSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ReadingProfilesSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Manga, right to left')).toBeVisible()
    await expect(await canvas.findByText('Webtoon scroll')).toBeVisible()
    await expect(await canvas.findByText('Night reading')).toBeVisible()
    await expect(await canvas.findByText('Everything else')).toBeVisible()
  },
}

export const EditAProfile: Story = {
  play: async ({ canvas, userEvent }) => {
    // The first row is the fixed default, which has no name to edit.
    await canvas.findByText('Manga, right to left')
    const [, edit] = await canvas.findAllByRole('button', { expanded: false })
    await userEvent.click(edit)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Name' })).toHaveValue('Manga, right to left'))
    await expect(await canvas.findByRole('button', { name: 'Cancel' })).toBeVisible()
  },
}

export const NewProfile: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const name = await canvas.findByRole('textbox', { name: 'Name' })
    await waitFor(() => expect(name).toHaveValue(''))
    await userEvent.type(name, 'Tablet landscape')
    await waitFor(() => expect(name).toHaveValue('Tablet landscape'))
  },
}

/** A second press closes an empty form, and leaves one with something typed in it alone. */
export const NewProfileAgain: Story = {
  play: async ({ canvas, userEvent }) => {
    const add = await canvas.findByRole('button', { name: 'New profile' })
    await userEvent.click(add)
    await canvas.findByRole('textbox', { name: 'Name' })
    await userEvent.click(add)
    await waitFor(() => expect(canvas.queryByRole('textbox', { name: 'Name' })).toBeNull())
    await userEvent.click(add)
    const name = await canvas.findByRole('textbox', { name: 'Name' })
    await userEvent.type(name, 'Tablet')
    await userEvent.click(add)
    await waitFor(() => expect(name).toHaveFocus())
    await expect(name).toHaveValue('Tablet')
  },
}

export const EnhanceFields: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const level = await canvas.findByRole('radiogroup', { name: 'Enhance' })
    await waitFor(() => expect(within(level).getByRole('radio', { name: 'Off' })).toBeChecked())
    await expect(canvas.queryByLabelText('Method', { selector: 'input' })).toBeNull()

    await userEvent.click(within(level).getByText('Always'))
    const method = await canvas.findByLabelText('Method', { selector: 'input' })
    await waitFor(() => expect(method).toHaveValue('Maki 2x'))
    await expect(
      await canvas.findByText('Server methods apply only when the admin has enabled them; otherwise the fallback is used.'),
    ).toBeVisible()

    await userEvent.click(method)
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(7))
    await expect(body.getByRole('option', { name: 'Maki 2x Pro' })).toBeVisible()
    await userEvent.click(await body.findByRole('option', { name: 'Balanced' }))
    await expect(await canvas.findByText('Between Light and Strong')).toBeVisible()
  },
}

/** A reader who never picked a method gets the server's default, and the editor shows that one. */
export const EnhanceFollowsTheServerDefault: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/reader'), () =>
        HttpResponse.json({ defaults: { ...DEFAULT_PREFS, enhance: 'always' }, pushToKavita: false, enhanceDefault: 'realesrgan-av3' }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText(/enhance Always, Real-ESRGAN/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const level = await canvas.findByRole('radiogroup', { name: 'Enhance' })
    await userEvent.click(within(level).getByText('Always'))
    const method = await canvas.findByLabelText('Method', { selector: 'input' })
    await waitFor(() => expect(method).toHaveValue('Real-ESRGAN'))
  },
}

export const DeleteAProfile: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Manga, right to left/ }))
    const remove = await canvas.findByRole('button', { name: 'Delete profile' })
    await userEvent.click(remove)
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(dialog).toBeVisible())
    await expect(await within(dialog).findByText("The profile and its reader settings are removed. This can't be undone.")).toBeVisible()
  },
}

export const NoProfiles: Story = {
  parameters: { msw: settingsMsw(http.get(api('/readingprofiles'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'New profile' })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { expanded: false })).toHaveLength(1))
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/readingprofiles'), () => neverResolve())) },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull())
    await expect(within(canvasElement).queryByText('Everything else')).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/readingprofiles'), () => failWith(500, 'Profiles table is locked'))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your reader profiles")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await pastTheClaimWindow()
    await expect(toastsSaying('Profiles table is locked')).toHaveLength(0)
  },
}

/** Default lives in the reader settings, so their failure is the list's failure too. */
export const ReaderSettingsFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/settings/reader'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your reader profiles")).toBeVisible()
  },
}

export const TapZoneFields: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const layouts = await canvas.findByRole('radiogroup', { name: 'Tap zone layout' })
    await userEvent.click(within(layouts).getByText('Edges'))
    await expect(await canvas.findByText(/Both edges go forward/)).toBeVisible()
    await userEvent.click(canvas.getByRole('switch', { name: /^Tap zones/ }))
    await waitFor(() => expect(canvas.queryByRole('radiogroup', { name: 'Tap zone layout' })).toBeNull())
  },
}
