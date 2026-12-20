import { http, HttpResponse } from 'msw'
import { settingsMsw } from '@sb/mocks/settings'
import { api, getFail, getJson } from '@sb/mocks/api'
import { bodyOf, clickBtn, clickRole, expect, goneRole, goneText, isChecked, noRole, roleCount, rolePlay, route, seeRole, seeRoles, seeText, textPlay, wf, withAfterSignIn, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import SettingsPage from './SettingsPage'

const at = (q?: string) => route('/settings', [q ? `/settings?${q}` : '/settings'])
const seeTab = async (c: Scope, name: string) => expect(await c.findByRole('tab', { name, selected: true })).toBeVisible()
const tabHeadings = (q: string, ...headings: string[]): Story => ({ parameters: at(q), play: async ({ canvas }) => { await seeRoles(canvas, 'heading', ...headings) } })
const signedInTab = (q: string, play: Story['play'], extra?: Partial<NonNullable<Story['parameters']>>): Story => ({ decorators: [withAfterSignIn], parameters: { ...at(q), ...extra }, play })
const meta = { component: SettingsPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...at(), msw: settingsMsw() } } satisfies Meta<typeof SettingsPage>
export default meta
type Story = StoryObj<typeof meta>
const tabNames = ['Account', 'Preferences', 'Reading', 'Library', 'Downloads', 'Integrations', 'Users & security', 'System']
const upgraded = settingsMsw(getJson('/system/status', { version: '0.37.0', upgradedFrom: '0.36.0' }))
export const AdminAllTabs: Story = {
  play: async ({ canvas }) => { await seeRoles(canvas, 'tab', ...tabNames); await seeRole(canvas, 'heading', 'Sign-in'); await seeRole(canvas, 'button', 'Run setup guide') },
}
export const SwitchTab: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'tab', 'Library')
    await seeRole(canvas, 'heading', 'Root folders')
    await seeText(canvas, '/library/manga')
    await noRole(canvas, 'heading', 'Sign-in')
  },
}
export const PreferencesTab = tabHeadings('tab=preferences', 'Appearance', 'Push notifications')
export const ReadingTab = tabHeadings('tab=reading', 'Kavita read sync', 'OPDS catalogue')
export const LibraryTab: Story = {
  parameters: at('tab=library'), play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Metadata database'); await seeText(canvas, /Snapshot on disk/) },
}
export const DownloadsTab = tabHeadings('tab=downloads', 'Download queue', 'Upgrade scan')
export const IntegrationsTab = tabHeadings('tab=integrations', 'Kavita', 'Suwayomi')
export const UsersTab: Story = { parameters: at('tab=users'), play: textPlay('Noa') }
export const SystemTab = signedInTab('tab=system', async ({ canvas }) => {
  await seeRole(canvas, 'heading', 'Backup & restore')
  await roleCount(canvas, 'button', 'Restore', 1)
  await seeRole(canvas, 'button', 'All backups (3)')
  await isChecked(canvas, 'switch', 'Analyze new files and run daily reconciliation')
})
export const DeepLinkToCard = signedInTab('s=backup', async ({ canvas }) => {
  await seeTab(canvas, 'System')
  await wf(() => expect(canvas.getByRole('heading', { name: 'Backup & restore' })).toBeVisible())
})
export const LegacyTabAlias = signedInTab('tab=connections', async ({ canvas }) => { await seeTab(canvas, 'Downloads') })
export const Reader: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await seeRoles(canvas, 'tab', 'Account', 'Preferences')
    await noRole(canvas, 'tab', 'Downloads')
    await noRole(canvas, 'tab', 'System')
    await noRole(canvas, 'button', 'Run setup guide')
  },
}
export const ReaderPreferences: Story = {
  parameters: { auth: 'reader', ...at('tab=preferences') }, play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Appearance'); await noRole(canvas, 'heading', 'Content rating') },
}
export const ReaderReading: Story = { parameters: { auth: 'reader', ...at('tab=reading') }, play: rolePlay('heading', 'OPDS catalogue') }
export const UnsavedChangesGuard: Story = {
  parameters: at('tab=downloads'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, /^Chapters at once.*2/)
    const field = await canvas.findByRole('textbox', { name: 'Concurrent chapter downloads' })
    await wf(() => expect(field).toHaveValue('2'))
    await userEvent.clear(field)
    await userEvent.type(field, '4')
    await clickRole(canvas, userEvent, 'tab', 'Account')
    await seeText(body, 'Discard unsaved changes?')
    await clickBtn(body, userEvent, 'Keep editing')
    await goneText(body, 'Discard unsaved changes?')
    await seeTab(canvas, 'Downloads')
  },
}
export const UsersFailedToLoad: Story = {
  parameters: { ...at('tab=users'), msw: settingsMsw(getFail('/users', 500), getFail('/users/auditlog', 500)) }, play: async ({ canvas }) => { await seeTab(canvas, 'Users & security') },
}
export const NewTab: Story = {
  parameters: { msw: upgraded, ...at('tab=new') },
  play: async ({ canvas, userEvent }) => {
    await seeTab(canvas, 'New')
    await seeRoles(canvas, 'heading', 'Reading status New', 'Drop folder New')
    await noRole(canvas, 'heading', /^Sign-in/)
    await seeRole(canvas, 'heading', 'Volume releases')
    const approve = await canvas.findByRole('button', { name: /^Approve automatically New/ })
    await wf(() => expect(approve).toBeVisible())
    await goneRole(canvas, 'button', /^Auto-grab size limit/)
    await userEvent.click(approve)
    await expect(await canvas.findByRole('switch', { name: /Approve volume releases automatically/ })).toHaveAccessibleName(/^Approve volume releases automatically New /)
    await userEvent.click(canvas.getByRole('button', { name: /^Back/ }))
    await seeText(canvas, /^New in here: Skip the recap of the previous chapter, Hide credit pages/)
    const inReading = await canvas.findAllByRole('link', { name: 'In Reading' })
    await userEvent.click(inReading.find((a) => a.getAttribute('href')?.endsWith('s=reading-status'))!)
    await seeTab(canvas, 'Reading')
    await seeRole(canvas, 'heading', 'Reading status New')
  },
}
export const NewTabOpensOnAccount: Story = {
  parameters: { msw: upgraded }, play: async ({ canvas }) => { await seeRole(canvas, 'tab', 'New'); await seeTab(canvas, 'Account') },
}
let freshStatusServed = false
export const NoNewTabOnFreshInstall: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/system/status'), () => { freshStatusServed = true; return HttpResponse.json({ version: '0.37.0', upgradedFrom: null }) })),
  },
  beforeEach: () => { freshStatusServed = false },
  play: async ({ canvas }) => { await wf(() => expect(freshStatusServed).toBe(true)); await seeRole(canvas, 'heading', 'Sign-in'); await noRole(canvas, 'tab', 'New') },
}
export const NestedSettingDeepLink = signedInTab('s=hide-credit-pages', async ({ canvas }) => {
  await seeTab(canvas, 'Reading')
  await wf(() => expect(canvas.getByRole('heading', { name: 'Reader profiles' })).toBeVisible())
}, { msw: upgraded })
