import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { recordServer } from '../../../.storybook/mocks/record'
import { onPhone } from '../../../.storybook/phone'
import { qualityFormats, upgradeProfiles, upgradeSettings } from '../../../.storybook/mocks/settings/data'
import { UpgradeScanSection } from '../../pages/settings/DownloadCards'
import { QualityFormatsSection, UpgradeProfilesSection } from './UpgradeProfilesSection'

const meta = {
  component: UpgradeProfilesSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 900 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof UpgradeProfilesSection>

export default meta
type Story = StoryObj<typeof meta>

async function dialogOf(canvasElement: HTMLElement) {
  const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

const revealUnused = async (canvas: ReturnType<typeof within>, userEvent: { click: (element: Element) => Promise<void> }) =>
  userEvent.click(await canvas.findByRole('button', { name: '1 more profile no series uses' }))

export const Profiles: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Balanced')).toBeVisible()
    const balanced = await canvas.findByRole('button', { name: /^Balanced/ })
    await expect(balanced).toHaveTextContent('Default')
    await expect(balanced).toHaveTextContent('9 series')
    await expect(balanced).toHaveTextContent('Stops at Scanlator')
    // One that no series uses waits behind the button, which hands it the focus.
    await expect(canvas.queryByText('Storage saver')).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: '1 more profile no series uses' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Storage saver.*Never upgrades/ })).toHaveFocus())
  },
}

/** Green only for what runs: with the daily scan off no profile upgrades anything. */
export const ProfilesWaitForTheScan: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/settings/upgrades'), () => HttpResponse.json({ ...upgradeSettings, enabled: false }))),
  },
  play: async ({ canvas, userEvent }) => {
    await revealUnused(canvas, userEvent)
    await waitFor(() => expect(canvas.getAllByText('Waits for the daily scan').length).toBeGreaterThan(0))
    await expect(canvas.queryByText('Upgrades on')).toBeNull()
    await expect(canvas.getAllByText('Upgrades off').length).toBeGreaterThan(0)
  },
}

const upgrades = recordServer('/settings/upgrades', upgradeSettings)

/** A profile that was the default for a moment keeps its row. */
export const DefaultForAMoment: Story = {
  parameters: { msw: settingsMsw(...upgrades.handlers) },
  beforeEach: upgrades.reset,
  render: () => (
    <>
      <UpgradeScanSection />
      <UpgradeProfilesSection />
    </>
  ),
  play: async ({ canvas, userEvent }) => {
    const pick = async (name: string) => {
      const select = await canvas.findByRole('combobox', { name: 'Default profile' })
      await waitFor(() => expect(select).toBeEnabled())
      await userEvent.click(select)
      await userEvent.click(await within(document.body).findByRole('option', { name }))
    }
    await canvas.findByRole('button', { name: '1 more profile no series uses' })
    await pick('Storage saver')
    await expect(await canvas.findByRole('button', { name: /^Storage saver.*Default/ })).toBeVisible()
    await pick('Balanced')
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Balanced.*Default/ })).toBeVisible())
    await expect(canvas.getByRole('button', { name: /^Storage saver/ })).toBeVisible()
  },
}

export const NoneInUse: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/upgrade-profiles'), () => HttpResponse.json(upgradeProfiles.map((p) => ({ ...p, seriesCount: 0 })))),
      http.get(api('/settings/upgrades'), () => HttpResponse.json({ ...upgradeSettings, defaultProfileId: null })),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^\d+ profiles no series uses$/ }))
    await expect(await canvas.findByRole('button', { name: /^Balanced/ })).toBeVisible()
  },
}

export const NoProfilesYet: Story = {
  parameters: { msw: settingsMsw(http.get(api('/upgrade-profiles'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No quality profiles yet')).toBeVisible()
    await expect(await canvas.findByText('Series without one use whatever the instance default is set to.')).toBeVisible()
  },
}

export const ProfilesLoading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/upgrade-profiles'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'New profile' })).toBeVisible()
    await expect(canvas.queryByText('No quality profiles yet')).toBeNull()
  },
}

export const ProfilesLoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/upgrade-profiles'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load quality profiles")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const ProfileInUseCannotBeDeleted: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByText('Balanced'))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByRole('button', { name: 'Delete profile' })).toBeDisabled()
    await expect(await dialog.findByText('Unpin it from every series first')).toBeVisible()
  },
}

export const UntilScoreProfile: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/upgrade-profiles'), () => HttpResponse.json([{ ...upgradeProfiles[0], upgradeUntilScore: 150 }])),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Keeps taking better scoring copies until one scores 150/)).toBeVisible()
  },
}

const profile = recordServer('/upgrade-profiles/1', upgradeProfiles[0])

/** Opened and saved as it is, a profile goes back as it came. */
export const EditAProfile: Story = {
  parameters: { msw: settingsMsw(...profile.handlers) },
  beforeEach: profile.reset,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByText('Balanced'))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByRole('textbox', { name: 'Name' })).toHaveValue('Balanced')
    await expect(await dialog.findByText('902 files')).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Scanlator: same as Official above' })).toHaveAttribute('aria-pressed', 'true')
    await expect(dialog.getByRole('button', { name: 'Allow Unknown' })).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: /^What scores points/ }))
    await expect(await dialog.findByRole('textbox', { name: 'Score for Official digital' })).toHaveValue('40')
    await userEvent.click(dialog.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(profile.sent).toHaveLength(1))
    const { id: _, version: __, seriesCount: ___, ...stored } = upgradeProfiles[0]
    await expect(profile.sent[0]).toEqual(stored)
    await waitFor(() => expect(within(document.body).queryByRole('dialog')).toBeNull())
  },
}

/** With the arrows, with the keys on the grip and out of the list, each heard by a screen reader. */
export const EditMoveAKind: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const heard = (text: string) => waitFor(() => expect(document.querySelector('.sr-live')).toHaveTextContent(text))
    await userEvent.click(await canvas.findByText('Balanced'))
    const dialog = await dialogOf(canvasElement)
    await dialog.findByText('902 files')
    await userEvent.click(dialog.getByRole('button', { name: 'Move the good enough line down' }))
    await heard('Maki stops after Aggregator')
    await expect(dialog.getByRole('button', { name: 'Move the good enough line down' })).toHaveFocus()
    await waitFor(() => expect(dialog.getByRole('status')).toHaveTextContent('112 files'))

    const grip = dialog.getByRole('button', { name: 'Move Aggregator' })
    grip.focus()
    await userEvent.keyboard('{ArrowDown}')
    await heard('Aggregator moved to position 4 of 4, below the line')
    await expect(dialog.getByRole('button', { name: 'Move Aggregator' })).toHaveFocus()

    await userEvent.click(dialog.getByRole('button', { name: 'Never download Volume' }))
    await heard('Volume is never downloaded')
    await expect(dialog.getByRole('button', { name: 'Allow Volume' })).toHaveFocus()
    await expect(dialog.getByText('Not saved')).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'Allow Volume' }))
    await heard('Volume moved to position 1 of 4, good enough')
  },
}

export const EditUpgradesOff: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await revealUnused(canvas, userEvent)
    await userEvent.click(await canvas.findByText('Storage saver'))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('Upgrades are off. Maki keeps the first copy.')).toBeVisible()
    await userEvent.click(dialog.getByRole('switch', { name: 'Upgrade files' }))
    await expect(await dialog.findByText('No series uses this profile yet.')).toBeVisible()
  },
}

export const EditCountFailed: Story = {
  parameters: { msw: settingsMsw(http.post(api('/upgrade-profiles/preview'), () => failWith(500))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByText('Balanced'))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText("Couldn't count your files", {}, { timeout: 10_000 })).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Save' })).toBeEnabled()
  },
}

/** On a phone the count is a line over Save, which opens. */
export const EditOnPhone: Story = {
  ...onPhone(),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByText('Balanced'))
    const dialog = await dialogOf(canvasElement)
    const line = await dialog.findByRole('button', { name: '902 files would be replaced' })
    await userEvent.click(line)
    await waitFor(() => expect(dialog.getByText('With these choices')).toBeVisible())
  },
}

export const NewProfile: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const dialog = await dialogOf(canvasElement)
    const name = await dialog.findByRole('textbox', { name: 'Name' })
    await waitFor(() => expect(name).toHaveFocus())
    await expect(dialog.getByRole('button', { name: 'Create' })).toBeDisabled()
    await userEvent.type(name, 'Volumes only')
    await userEvent.click(dialog.getByRole('button', { name: 'Create' }))
    await expect(await within(document.body).findByText('Profile created')).toBeVisible()
  },
}

/** Closing it with something typed asks first; Discard does not. */
export const NewProfileAsksBeforeClosing: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(document.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const dialog = await dialogOf(canvasElement)
    const name = await dialog.findByRole('textbox', { name: 'Name' })
    await waitFor(() => expect(name).toHaveFocus())
    await userEvent.type(name, 'Volumes only')
    await userEvent.keyboard('{Escape}')
    await userEvent.click(await body.findByRole('button', { name: 'Keep editing' }))
    await expect(name).toHaveValue('Volumes only')
    await userEvent.click(dialog.getByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
  },
}

export const NewProfileRejected: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/upgrade-profiles'), () => failWith(409, 'A profile with that name already exists.'))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New profile' }))
    const dialog = await dialogOf(canvasElement)
    await userEvent.type(await dialog.findByRole('textbox', { name: 'Name' }), 'Balanced')
    await userEvent.click(dialog.getByRole('button', { name: 'Create' }))
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Create' })).toBeEnabled())
    await expect(within(document.body).queryByText('Profile created')).toBeNull()
  },
}

export const DeleteUnusedProfile: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(document.body)
    await revealUnused(canvas, userEvent)
    await userEvent.click(await canvas.findByText('Storage saver'))
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await dialog.findByRole('button', { name: 'Delete profile' }))
    await expect(await body.findByText('Delete Storage saver?')).toBeVisible()
    await expect(await body.findByText("The profile is removed. This can't be undone.")).toBeVisible()
  },
}

export const Formats: Story = {
  render: () => <QualityFormatsSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Official digital')).toBeVisible()
    await expect(await canvas.findByText('Lossless scans')).toBeVisible()
    await expect(await canvas.findByText('Tiny files')).toBeVisible()
  },
}

export const FormatsEmpty: Story = {
  render: () => <QualityFormatsSection />,
  parameters: { msw: settingsMsw(http.get(api('/quality-formats'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No quality formats yet.')).toBeVisible()
  },
}

export const FormatsLoading: Story = {
  render: () => <QualityFormatsSection />,
  parameters: { msw: settingsMsw(http.get(api('/quality-formats'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'New format' })).toBeVisible()
    await expect(canvas.queryByText('No quality formats yet.')).toBeNull()
  },
}

export const FormatsLoadFailed: Story = {
  render: () => <QualityFormatsSection />,
  parameters: { msw: settingsMsw(http.get(api('/quality-formats'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load quality formats")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const EditFormat: Story = {
  render: () => <QualityFormatsSection />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByText('Official digital'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Name' })).toHaveValue('Official digital'))
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Remove condition' })).toHaveLength(qualityFormats[0].conditions.length))
    await expect(await canvas.findByRole('button', { name: 'Add condition' })).toBeVisible()
  },
}

export const NewFormat: Story = {
  render: () => <QualityFormatsSection />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'New format' }))
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Name' }), 'Wide pages')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Create' })).toBeEnabled())
  },
}

export const DeleteFormatConfirm: Story = {
  render: () => <QualityFormatsSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByText('Tiny files'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Delete format' }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('Delete Tiny files?')).toBeVisible()
    await expect(await dialog.findByText("Removed from every profile that scores it. This can't be undone.")).toBeVisible()
  },
}
