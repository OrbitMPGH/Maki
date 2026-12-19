import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { failApi, getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { qualityFormats, upgradeProfiles } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, clickText, isDisabled, isEnabled, noText, openDialog, seeRole, seeText, textPlay, withMaxWidth,
} from '../../../.storybook/storyHelpers'
import { QualityFormatsSection, UpgradeProfilesSection } from './UpgradeProfilesSection'

const meta = {
  component: UpgradeProfilesSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(900)],
} satisfies Meta<typeof UpgradeProfilesSection>

export default meta
type Story = StoryObj<typeof meta>

const prof = (play: Story['play'], ...h: HttpHandler[]): Story => ({ ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play })
const fmt = (play: Story['play'], ...h: HttpHandler[]): Story => ({
  render: () => <QualityFormatsSection />, ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play,
})

export const Profiles = prof(textPlay('Balanced', 'Storage saver', 'Never upgrades', /Prefers official releases but accepts good scanlations./))
export const NoProfilesYet = prof(textPlay('No quality profiles yet', 'Series without one use whatever the instance default is set to.'), getJson('/upgrade-profiles', []))
export const ProfilesLoading = prof(async ({ canvas }) => {
  await seeRole(canvas, 'button', 'New profile')
  await noText(canvas, 'No quality profiles yet')
}, getHang('/upgrade-profiles'))
export const ProfilesLoadFailed = prof(async ({ canvas }) => {
  await seeText(canvas, "Couldn't load quality profiles")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/upgrade-profiles'))
export const ProfileInUseCannotBeDeleted = prof(async ({ canvas, userEvent }) => {
  await clickText(canvas, userEvent, 'Balanced')
  await clickText(canvas, userEvent, 'Storage saver')
  const buttons = await canvas.findAllByRole('button', { name: 'Delete profile' })
  await waitFor(() => expect(buttons[0]).toBeDisabled())
  await waitFor(() => expect(buttons[1]).toBeEnabled())
  await seeText(canvas, 'Unpin it from every series first')
})
export const UntilScoreProfile = prof(
  textPlay(/Keeps taking better scoring copies until one scores 150/),
  getJson('/upgrade-profiles', [{ ...upgradeProfiles[0], upgradeUntilScore: 150 }]),
)
export const EditAProfile = prof(async ({ canvas, userEvent }) => {
  await clickText(canvas, userEvent, 'Balanced')
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Name' })).toHaveValue('Balanced'))
  await seeText(canvas, 'Tier order')
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Score for Official digital' })).toHaveValue('40'))
})
export const EditMoveATier = prof(async ({ canvas, userEvent }) => {
  await clickText(canvas, userEvent, 'Balanced')
  await clickBtn(canvas, userEvent, 'Move Official down')
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Save' })[0]).toBeEnabled())
})
export const NewProfile = prof(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New profile')
  const name = await canvas.findByRole('textbox', { name: 'Name' })
  await isDisabled(canvas, 'button', 'Create')
  await userEvent.type(name, 'Volumes only')
  await isEnabled(canvas, 'button', 'Create')
  await clickBtn(canvas, userEvent, 'Create')
  await seeText(bodyOf(), 'Profile created')
})
export const NewProfileRejected = prof(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New profile')
  await userEvent.type(await canvas.findByRole('textbox', { name: 'Name' }), 'Balanced')
  await clickBtn(canvas, userEvent, 'Create')
  await isEnabled(canvas, 'button', 'Create')
  await noText(bodyOf(), 'Profile created')
}, failApi('post', '/upgrade-profiles', 409, 'A profile with that name already exists.'))
export const DeleteUnusedProfile = prof(async ({ canvas, canvasElement, userEvent }) => {
  await clickText(canvas, userEvent, 'Storage saver')
  const d = await openDialog(canvas, userEvent, 'Delete profile', undefined, canvasElement)
  await seeText(d, 'Delete Storage saver?', "The profile is removed. This can't be undone.")
})

export const Formats = fmt(textPlay('Official digital', 'Lossless scans', 'Tiny files'))
export const FormatsEmpty = fmt(textPlay('No quality formats yet.'), getJson('/quality-formats', []))
export const FormatsLoading = fmt(async ({ canvas }) => {
  await seeRole(canvas, 'button', 'New format')
  await noText(canvas, 'No quality formats yet.')
}, getHang('/quality-formats'))
export const FormatsLoadFailed = fmt(async ({ canvas }) => {
  await seeText(canvas, "Couldn't load quality formats")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/quality-formats'))
export const EditFormat = fmt(async ({ canvas, userEvent }) => {
  await clickText(canvas, userEvent, 'Official digital')
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Name' })).toHaveValue('Official digital'))
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Remove condition' })).toHaveLength(qualityFormats[0].conditions.length))
  await seeRole(canvas, 'button', 'Add condition')
})
export const NewFormat = fmt(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New format')
  await userEvent.type(await canvas.findByRole('textbox', { name: 'Name' }), 'Wide pages')
  await isEnabled(canvas, 'button', 'Create')
})
export const DeleteFormatConfirm = fmt(async ({ canvas, canvasElement, userEvent }) => {
  await clickText(canvas, userEvent, 'Tiny files')
  const d = await openDialog(canvas, userEvent, 'Delete format', undefined, canvasElement)
  await seeText(d, 'Delete Tiny files?', "Removed from every profile that scores it. This can't be undone.")
})
