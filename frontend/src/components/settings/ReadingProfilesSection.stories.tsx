import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import {
  bodyOf, clickBtn, clickRole, clickText, isChecked, noText, openDialog, seeRole, seeText, textPlay, withMaxWidth,
} from '../../../.storybook/storyHelpers'
import { DEFAULT_PREFS } from '../../pages/reader/prefs'
import { ReadingProfilesSection } from './ReadingProfilesSection'

const meta = {
  component: ReadingProfilesSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof ReadingProfilesSection>

export default meta
type Story = StoryObj<typeof meta>

const story = (play: Story['play'], ...h: HttpHandler[]): Story => ({ ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play })

export const Default = story(textPlay('Manga, right to left', 'Webtoon scroll', 'Night reading', 'Everything else'))
export const EditAProfile = story(async ({ canvas, userEvent }) => {
  await canvas.findByText('Manga, right to left')
  await userEvent.click((await canvas.findAllByRole('button', { expanded: false }))[1])
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Name' })).toHaveValue('Manga, right to left'))
  await seeRole(canvas, 'button', 'Cancel')
})
export const NewProfile = story(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New profile')
  const name = await canvas.findByRole('textbox', { name: 'Name' })
  await waitFor(() => expect(name).toHaveValue(''))
  await userEvent.type(name, 'Tablet landscape')
  await waitFor(() => expect(name).toHaveValue('Tablet landscape'))
})
export const EnhanceFields = story(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New profile')
  const level = within(await canvas.findByRole('radiogroup', { name: 'Enhance' }))
  await isChecked(level, 'radio', 'Off')
  await expect(canvas.queryByLabelText('Method', { selector: 'input' })).toBeNull()
  await clickText(level, userEvent, 'Always')
  const method = await canvas.findByLabelText('Method', { selector: 'input' })
  await waitFor(() => expect(method).toHaveValue('Maki 2x'))
  await seeText(canvas, 'Server methods apply only when the admin has enabled them; otherwise the fallback is used.')
  await userEvent.click(method)
  const body = bodyOf(canvasElement)
  await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(6))
  await clickRole(body, userEvent, 'option', 'Balanced')
  await seeText(canvas, 'Between Light and Strong')
})
export const EnhanceFollowsTheServerDefault = story(async ({ canvas, userEvent }) => {
  await seeText(canvas, /enhance Always, Real-ESRGAN/)
  await clickBtn(canvas, userEvent, 'New profile')
  await clickText(within(await canvas.findByRole('radiogroup', { name: 'Enhance' })), userEvent, 'Always')
  const method = await canvas.findByLabelText('Method', { selector: 'input' })
  await waitFor(() => expect(method).toHaveValue('Real-ESRGAN'))
}, getJson('/settings/reader', { defaults: { ...DEFAULT_PREFS, enhance: 'always' }, pushToKavita: false, enhanceDefault: 'realesrgan-av3' }))
export const DeleteAProfile = story(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, /^Manga, right to left/)
  const d = await openDialog(canvas, userEvent, 'Delete profile', undefined, canvasElement)
  await seeText(d, "The profile and its reader settings are removed. This can't be undone.")
})
export const NoProfiles = story(async ({ canvas }) => {
  await seeRole(canvas, 'button', 'New profile')
  await waitFor(() => expect(canvas.getAllByRole('button', { expanded: false })).toHaveLength(1))
}, getJson('/readingprofiles', []))
export const Loading = story(async ({ canvasElement }) => {
  await waitFor(() => expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull())
  await noText(within(canvasElement), 'Everything else')
}, getHang('/readingprofiles'))
export const LoadFailed = story(async ({ canvas }) => {
  await seeText(canvas, "Couldn't load your reader profiles")
  await seeRole(canvas, 'button', 'Retry')
  await pastTheClaimWindow()
  await expect(toastsSaying('Profiles table is locked')).toHaveLength(0)
}, getFail('/readingprofiles', 500, 'Profiles table is locked'))
export const ReaderSettingsFailed = story(textPlay("Couldn't load your reader profiles"), getFail('/settings/reader'))
export const TapZoneFields = story(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'New profile')
  await clickText(within(await canvas.findByRole('radiogroup', { name: 'Tap zone layout' })), userEvent, 'Edges')
  await seeText(canvas, /Both edges go forward/)
  await clickRole(canvas, userEvent, 'switch', /^Tap zones/)
  await waitFor(() => expect(canvas.queryByRole('radiogroup', { name: 'Tap zone layout' })).toBeNull())
})
