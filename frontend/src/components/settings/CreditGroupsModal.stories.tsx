import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import {
  bodyOf, calledWith, clickBtn, clickText, dialogOf, isDisabled, isEnabled, noRole, noText, openDialog,
  phoneViewport, seeRole, seeText, type Scope,
} from '../../../.storybook/storyHelpers'
import { CreditGroupsModal } from './CreditGroupsModal'

const meta = {
  component: CreditGroupsModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { layout: 'fullscreen', msw: settingsMsw() },
} satisfies Meta<typeof CreditGroupsModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
type DlgFn = (d: Scope, ctx: PlayCtx) => Promise<void>

const dlg = (el: HTMLElement) => dialogOf('Release groups', el)
const story = (run: DlgFn, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => run(await dlg(ctx.canvasElement), ctx),
})
const namePut = (spy: ReturnType<typeof fn>) =>
  spyJson<{ noticeIds: number[]; name: string }>('put', '/creditgroups/name', (b) => spy(b), (b) => ({ named: b.noticeIds.length }))

export const Default = story(async (d) => {
  await seeRole(d, 'region', 'Moonlit Scans')
  await seeText(d, /We are recruiting typesetters/, 'Bottom 28% of a page')
  await expect((await d.findAllByText('Lanterns Over Kasumi'))[0]).toBeVisible()
  await isEnabled(d, 'button', 'Give to 12 chapters')
  await seeRole(d, 'button', /^Site ads/)
})

const onName = fn()
export const SuggestedName = story(async (d, { userEvent }) => {
  await clickBtn(d, userEvent, /^Paper Crane/)
  await seeText(d, /Read off the image text/, 'Also read as PAPER CRNE, Paper Crone', 'Confirm the name before giving it to chapters.')
  await isDisabled(d, 'button', 'Give to chapters')
  await clickBtn(d, userEvent, 'Confirm name')
  await calledWith(onName, { noticeIds: [4, 5], name: 'Paper Crane' })
}, namePut(onName))

const onJoinedConfirm = fn()
export const JoinedByText = story(async (d, { userEvent }) => {
  await seeText(d, '1 to confirm')
  await seeRole(d, 'button', 'Confirm name')
  const notice = within(await d.findByRole('article', { name: 'Notice 11' }))
  await seeText(notice, 'Reads like Moonlit Scans')
  await clickBtn(notice, userEvent, 'Confirm')
  await calledWith(onJoinedConfirm, 11, { groupName: 'Moonlit Scans' })
}, spyJson('put', '/creditgroups/notices/:id', (b, p) => onJoinedConfirm(Number(p.id), b), { named: 1 }))

const onConfirmRest = fn()
export const ConfirmJoinedNotices = story(async (d, { userEvent }) => {
  await clickBtn(d, userEvent, 'Confirm name')
  await calledWith(onConfirmRest, { noticeIds: [1, 2, 11], name: 'Moonlit Scans' })
}, namePut(onConfirmRest))

const onAlikeName = fn()
export const UnnamedGroupReadsAlike = story(async (d, { userEvent }) => {
  await clickBtn(d, userEvent, /^Unnamed group/)
  await userEvent.type(await d.findByRole('textbox', { name: 'Group name' }), 'Rook Scans')
  await clickBtn(d, userEvent, 'Save name')
  await calledWith(onAlikeName, { noticeIds: [12, 13], name: 'Rook Scans' })
}, namePut(onAlikeName))

const onMerge = fn()
export const MergeGroups = story(async (d, { canvasElement, userEvent }) => {
  await clickBtn(d, userEvent, /^Paper Crane/)
  await clickBtn(d, userEvent, 'Merge into another group')
  const body = bodyOf(canvasElement)
  const targets = within(await body.findByRole('group', { name: 'Merge Paper Crane into' }))
  await noRole(targets, 'button', /^Paper Crane/)
  await isDisabled(body, 'button', 'Merge')
  await clickBtn(targets, userEvent, /^Moonlit Scans/)
  await clickBtn(body, userEvent, 'Merge into Moonlit Scans')
  await calledWith(onMerge, { noticeIds: [4, 5, 1, 2, 11], name: 'Moonlit Scans' })
  await seeText(body, 'Merged Paper Crane into Moonlit Scans')
}, namePut(onMerge))

const mkGroup = (name: string, chapters: number, noticeIds = [3], extra: Record<string, unknown> = {}) => ({
  key: `group:${name.toLowerCase()}`, name, nameSource: 'confirmed', kind: 'group', noticeIds,
  notices: noticeIds.length, series: 1, chapters, chaptersWithoutGroup: 0, variants: [], joinedNoticeIds: [], unconfirmed: 0, ...extra,
})
const manyGroups = {
  groups: [
    mkGroup('QMEGA SCANS', 40, [4, 5], { nameSource: 'suggested', kind: 'unknown' }),
    ...Array.from({ length: 28 }, (_, i) => mkGroup(`Team ${i + 1}`, 30 - i)),
    mkGroup('Omega Scans', 2, [1, 2], { series: 2 }),
  ],
}

export const MergeListWithManyGroups = story(async (d, { canvasElement, userEvent }) => {
  await clickBtn(d, userEvent, 'Merge into another group')
  const body = bodyOf(canvasElement)
  const list = await body.findByRole('group', { name: 'Merge QMEGA SCANS into' })
  const rows = await within(list).findAllByRole('button')
  await waitFor(() => expect(rows).toHaveLength(29))
  await expect(rows[0]).toHaveTextContent('Omega Scans')
  await waitFor(() => expect(rows[0].getBoundingClientRect().height).toBeGreaterThanOrEqual(24))
  await waitFor(() => expect(list.scrollHeight).toBeGreaterThan(list.clientHeight))
  await userEvent.type(await body.findByRole('textbox', { name: 'Find a group' }), 'team 2')
  await waitFor(() => expect(within(list).getAllByRole('button')).toHaveLength(10))
}, getJson('/creditgroups', manyGroups))

export const EnlargedImage = story(async (d, { canvasElement, userEvent }) => {
  await userEvent.click((await d.findAllByRole('button', { name: 'Enlarge the image' }))[0])
  const image = await (await dialogOf('Notice', canvasElement)).findByRole('img')
  await waitFor(() => expect(image).toHaveAttribute('src', expect.stringContaining('/creditgroups/notices/1/image?large=true')))
  await userEvent.keyboard('{Escape}')
  await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'Notice' })).toBeNull())
  await seeRole(d, 'region', 'Moonlit Scans')
})

export const EscapeClosesOnlyThePopover = story(async (d, { canvasElement, userEvent }) => {
  await clickBtn(d, userEvent, 'Merge into another group')
  const body = bodyOf(canvasElement)
  await seeRole(body, 'group', 'Merge Moonlit Scans into')
  await userEvent.keyboard('{Escape}')
  await waitFor(() => expect(body.queryByRole('group', { name: 'Merge Moonlit Scans into' })).toBeNull())
  await seeRole(d, 'region', 'Moonlit Scans')
})

const onUpdate = fn()
const noticeRes = {
  id: 1, hidden: false, accepted: true, override: 'keep', kind: 'group', groupName: 'Moonlit Scans', groupSource: 'confirmed',
  suggestedName: 'Moonlit Scans', invite: 'moonlit', whole: true, share: 1, tail: false, chapters: 26, series: 2,
  excerpt: 'MOONLIT SCANS | Translator: Hana | Cleaner: Ivo | Join us on Discord | Read it first on our site',
}
export const OverrideNotice = story(async (d, { userEvent }) => {
  const notice = within(await d.findByRole('article', { name: 'Notice 1' }))
  await clickText(notice, userEvent, 'Kept')
  await calledWith(onUpdate, 1, { override: 'Keep' })
}, spyJson('put', '/creditgroups/notices/:id', (b, p) => onUpdate(Number(p.id), b), noticeRes))

export const SiteAds = story(async (d, { userEvent }) => {
  await clickBtn(d, userEvent, /^Site ads/)
  await seeText(d, /Ads an aggregator site pastes into chapters/, 'Site ads never give a group to chapters.')
})

export const Unnamed = story(async (d, { userEvent }) => {
  await clickBtn(d, userEvent, /^No group name/)
  await seeText(d, /could not read a group name off these/, 'No chapter that carries it can be read right now.')
})

export const ApplyConfirmation = story(async (d, { canvasElement, userEvent }) => {
  const confirm = await openDialog(d, userEvent, 'Give to 12 chapters', 'Give Moonlit Scans to chapters', canvasElement)
  await seeText(confirm, /Maki renames these files on disk/)
})

export const ApplyResult = story(async (d, { canvasElement, userEvent }) => {
  const confirm = await openDialog(d, userEvent, 'Give to 12 chapters', 'Give Moonlit Scans to chapters', canvasElement)
  const result = await openDialog(confirm, userEvent, 'Give to 12 chapters', 'Given to chapters', canvasElement)
  await seeText(result, 'Files renamed', /name different groups/, /open in the reader/)
})

export const EveryNotice = story(async (d, { userEvent }) => {
  await clickText(d, userEvent, 'Every notice')
  await seeRole(d, 'button', /^Night Owl/)
})

export const Empty = story(async (d) => { await seeText(d, 'No hidden notices yet') }, getJson('/creditgroups', { groups: [] }))

export const LoadFailed = story(async (d) => {
  await seeText(d, "Couldn't load the release groups", 'Boom')
  await seeRole(d, 'button', 'Retry')
}, getFail('/creditgroups', 500, 'Boom'))

export const Loading = story(async (d, { canvasElement }) => {
  await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[role="dialog"] [aria-busy]')).not.toBeNull())
  await noText(d, 'No hidden notices yet')
}, getHang('/creditgroups'))

export const Phone: Story = {
  ...phoneViewport,
  play: async ({ canvasElement, userEvent }) => {
    const d = await dlg(canvasElement)
    await clickBtn(d, userEvent, /^Kitsune Translations/)
    await seeText(d, /Taken from chapters that already carry this group/)
  },
}
