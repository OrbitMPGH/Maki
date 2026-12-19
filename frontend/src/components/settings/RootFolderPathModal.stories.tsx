import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { clickBtn, dialogOf, isDisabled, isEnabled, noText, seeText, type Scope } from '../../../.storybook/storyHelpers'
import type { RootFolderPathCheck } from '../../api/hooks'
import { RootFolderPathModal } from './RootFolderPathModal'

const folder = { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true }
const check = (path: string): RootFolderPathCheck => ({
  id: 1, oldPath: folder.path, path, series: 24, foldersFound: 24, foldersMissing: 0, missingFolders: [], busy: [], warnings: [],
})

const meta = {
  component: RootFolderPathModal,
  tags: ['ai-generated'],
  args: { folder, onClose: fn() },
  parameters: { msw: settingsMsw(spyJson<{ path: string }>('post', '/rootfolder/:id/path/check', () => {}, ({ path }) => check(path))) },
} satisfies Meta<typeof RootFolderPathModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const story = (run: (m: Scope, ctx: PlayCtx) => Promise<void>): Story => ({
  play: async (ctx) => run(await dialogOf('Change root folder path', ctx.canvasElement), ctx),
})

export const NotCheckedYet = story(async (m) => {
  await seeText(m, 'Check the new path before saving.')
  await isDisabled(m, 'button', 'Save path')
})
export const SamePath = story(async (m, { userEvent }) => {
  await expect(await m.findByRole('textbox', { name: 'New path' })).toHaveValue(folder.path)
  await clickBtn(m, userEvent, 'Check')
  await seeText(m, "This is already the root folder's path.")
  await isDisabled(m, 'button', 'Save path')
})
export const ReadyToSave = story(async (m, { userEvent }) => {
  const field = await m.findByRole('textbox', { name: 'New path' })
  await userEvent.clear(field)
  await userEvent.type(field, '/mnt/new/manga')
  await clickBtn(m, userEvent, 'Check')
  await seeText(m, 'All 24 series folders are there.')
  await isEnabled(m, 'button', 'Save path')
  await noText(m, 'Check the new path before saving.')
})
