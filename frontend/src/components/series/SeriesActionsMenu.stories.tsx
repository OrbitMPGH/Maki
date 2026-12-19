import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { upgradeProfiles } from '../../../.storybook/mocks/series'
import {
  bodyOf, calledTimes, calledWith, clickBtn, clickRole, isDisabled, noRole, seeRole, seeRoles, seeText, withBox,
  type Scope, type TextMatch,
} from '../../../.storybook/storyHelpers'
import { SeriesActionsMenu } from './SeriesActionsMenu'

const meta = {
  component: SeriesActionsMenu,
  tags: ['ai-generated'],
  args: {
    monitorMode: 'All', incognito: 'Off', notificationMode: 'Default', upgradeProfileId: null, upgradeProfiles,
    readFileCleanup: 'Default', readFileCleanupActive: false, pageConversion: 'Default', canSetPageConversion: true,
    canEdit: true, canCleanUpReadFiles: true, canScanUpgrades: true, scanningUpgrades: false, searchingVolumes: false,
    canArchive: true, archived: false, canRemove: true,
    onRefreshChapters: fn(), onRefreshMetadata: fn(), onEditMetadata: fn(), onRescan: fn(), onMove: fn(), onRename: fn(),
    onSetMonitor: fn(), onSetIncognito: fn(), onSetNotify: fn(), onSetUpgradeProfile: fn(), onSetReadFileCleanup: fn(),
    onSetPageConversion: fn(), onScanUpgrades: fn(), onSearchVolumes: fn(), onArchive: fn(), onRestore: fn(), onRemove: fn(),
  },
  decorators: [withBox({ display: 'flex', justifyContent: 'flex-end', minHeight: 520 })],
} satisfies Meta<typeof SeriesActionsMenu>
export default meta

type Story = StoryObj<typeof meta>
type Props = Partial<ComponentProps<typeof SeriesActionsMenu>>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const readerArgs: Props = { canEdit: false, canCleanUpReadFiles: false, canSetPageConversion: false, canScanUpgrades: false, canArchive: false, canRemove: false }

async function openAt({ canvas, canvasElement, userEvent }: PlayCtx, ...rows: TextMatch[]) {
  await clickBtn(canvas, userEvent, 'More actions')
  const page = bodyOf(canvasElement)
  for (const name of rows) await clickRole(page, userEvent, 'menuitem', name)
  return page
}

const groupOf = async (page: Scope, name: TextMatch) => within(await page.findByRole('group', { name }))
const radioChecked = (scope: Scope, name: TextMatch) => waitFor(() => expect(scope.getByRole('menuitemradio', { name })).toHaveAttribute('aria-checked', 'true'))
const radioFocused = (scope: Scope, name: TextMatch) => waitFor(() => expect(scope.getByRole('menuitemradio', { name })).toHaveFocus())
const at = (rows: TextMatch[], run: (page: Scope, ctx: PlayCtx) => Promise<void>, args?: Props): Story => ({
  ...(args ? { args } : {}), play: async (ctx) => run(await openAt(ctx, ...rows), ctx),
})
const clickTriggers = (rows: TextMatch[], item: TextMatch, spy: (a: PlayCtx['args']) => unknown, args?: Props) =>
  at(rows, async (p, c) => { await clickRole(p, c.userEvent, 'menuitem', item); await calledTimes(spy(c.args), 1) }, args)

export const Admin = at([], async (p, c) => {
  await seeRoles(p, 'menuitem', 'Files', 'Automation', 'Upgrades')
  await noRole(p, 'menuitem', /^Monitor/)
  await clickRole(p, c.userEvent, 'menuitem', 'Refresh chapters')
  await calledTimes(c.args.onRefreshChapters, 1)
})
export const PrepareAhead = at(['Automation'], async (p, c) => {
  await seeRole(p, 'group', 'Monitor')
  const item = await p.findByRole('menuitem', { name: /Prepare ahead/ })
  await expect(item).toHaveTextContent('Default')
  await c.userEvent.click(item)
  await seeText(p, '1 chapter for each reader who read it in the last 14 days.')
  await clickRole(p, c.userEvent, 'menuitemradio', '10 chapters')
  await calledWith(c.args.onSetPrepareAhead, 10)
}, { prepareAhead: { chapters: null, defaultChapters: 1, days: 14 }, onSetPrepareAhead: fn() })
export const PrepareAheadHiddenWhileOff = at(['Automation'], async (p) => {
  await seeRole(p, 'group', 'Incognito')
  await noRole(p, 'menuitem', /Prepare ahead/)
})
export const ReaderCannotSetPrepareAhead = at([], async (p) => {
  await seeRole(p, 'group', 'Notify')
  await noRole(p, 'menuitem', 'Automation')
  await noRole(p, 'menuitem', /Prepare ahead/)
}, { ...readerArgs, prepareAhead: { chapters: 5, defaultChapters: 1, days: 14 }, onSetPrepareAhead: fn() })
export const PickMonitorMode = at(['Automation'], async (p, c) => {
  await seeText(p, 'Every chapter released from now on is wanted.')
  await c.userEvent.click((await groupOf(p, 'Monitor')).getByText('Smart'))
  await calledWith(c.args.onSetMonitor, 'Smart')
  await seeRole(p, 'group', 'Incognito')
})
export const ArrowKeysThroughAutomation = at(['Automation'], async (p, c) => {
  ;(await p.findByRole('menuitem', { name: /^Back/ })).focus()
  await c.userEvent.keyboard('{ArrowDown}')
  await radioFocused(await groupOf(p, 'Monitor'), 'All')
  await c.userEvent.keyboard('{ArrowDown}')
  const notify = await groupOf(p, 'Notify')
  await radioFocused(notify, 'Default')
  await c.userEvent.keyboard('{ArrowRight}')
  await radioFocused(notify, 'All')
  await c.userEvent.keyboard('{Enter}')
  await calledWith(c.args.onSetNotify, 'All')
  await c.userEvent.keyboard('{ArrowLeft}')
  await expect(p.getByRole('group', { name: 'Monitor' })).toBeVisible()
})
export const BackReturnsToGroupRow = at(['Files'], async (p, c) => {
  await seeRole(p, 'menuitem', 'Rescan files')
  ;(await p.findByRole('menuitem', { name: /^Back/ })).focus()
  await c.userEvent.keyboard('{Enter}')
  const files = await p.findByRole('menuitem', { name: 'Files' })
  await waitFor(() => expect(files).toHaveFocus())
  await noRole(p, 'menuitem', 'Rescan files')
})
export const PointerNavigationKeepsArrowKeys = at(['Files'], async (p, c) => {
  const menu = await p.findByRole('menu')
  await waitFor(() => expect(menu).toHaveFocus())
  await c.userEvent.keyboard('{ArrowDown}')
  await waitFor(() => expect(menu.ownerDocument.activeElement?.getAttribute('role')).toBe('menuitem'))
})
export const ArrowLeftGoesBack = at(['Files', /Page conversion/], async (p, c) => {
  await seeText(p, 'Files already converted stay as they are.')
  await c.userEvent.keyboard('{ArrowLeft}')
  await seeRole(p, 'menuitem', 'Rescan files')
  await c.userEvent.keyboard('{ArrowLeft}')
  await seeRole(p, 'menuitem', 'Edit metadata')
})
export const ReopensAtRoot = at(['Upgrades'], async (p, c) => {
  await seeRole(p, 'menuitem', 'Scan for upgrades')
  await c.userEvent.keyboard('{Escape}')
  await waitFor(() => expect(p.queryByRole('menu')).toBeNull())
  await openAt(c)
  await seeRole(p, 'menuitem', 'Edit metadata')
})
export const Remove = clickTriggers([], 'Remove from library', (a) => a.onRemove)
export const ReaderPermissions = at([], async (p) => {
  await seeRole(p, 'group', 'Notify')
  for (const name of ['Edit metadata', 'Files', 'Automation', 'Upgrades', /remove/i]) await noRole(p, 'menuitem', name)
}, readerArgs)
export const ReaderPicksNotify = at([], async (p, c) => {
  await c.userEvent.click((await groupOf(p, 'Notify')).getByText('Muted'))
  await calledWith(c.args.onSetNotify, 'Muted')
}, readerArgs)
export const PickPageConversion = at(['Files'], async (p, c) => {
  const item = await p.findByRole('menuitem', { name: /Page conversion/ })
  await expect(item).toHaveTextContent('Rules')
  await c.userEvent.click(item)
  await radioChecked(p, 'Follow the rules')
  await seeRoles(p, 'menuitemradio', 'Never', 'Smallest', 'Compact', 'Balanced', 'High', 'Lossless')
  p.getByRole('menuitemradio', { name: 'Balanced' }).focus()
  await c.userEvent.keyboard('{Enter}')
  await calledWith(c.args.onSetPageConversion, 'Balanced')
})
export const PageConversionNever = at(['Files'], async (p, c) => {
  const item = await p.findByRole('menuitem', { name: /Page conversion/ })
  await expect(item).toHaveTextContent('Never')
  await c.userEvent.click(item)
  await radioChecked(p, 'Never')
  await expect(c.args.onSetPageConversion).not.toHaveBeenCalled()
}, { pageConversion: 'Never' })
export const PageConversionFixedStop = at(['Files'], async (p) => {
  await expect(await p.findByRole('menuitem', { name: /Page conversion/ })).toHaveTextContent('Lossless')
}, { pageConversion: 'Lossless' })
export const UndoConversion = clickTriggers(['Files'], 'Undo conversion...', (a) => a.onUndoConversion, { onUndoConversion: fn() })
export const UndoConversionHiddenWhenNothingRestorable = at(['Files'], async (p) => {
  await seeRole(p, 'menuitem', /Page conversion/)
  await noRole(p, 'menuitem', /Undo conversion/)
})
export const UndoConversionHiddenForNonAdmin = at(['Files'], async (p) => {
  await seeRole(p, 'menuitem', 'Rescan files')
  await noRole(p, 'menuitem', /Undo conversion/)
}, { onUndoConversion: fn(), canSetPageConversion: false })
export const ScanRunning = at(['Upgrades'], async (p) => { await isDisabled(p, 'menuitem', 'Scan for upgrades') }, { scanningUpgrades: true, searchingVolumes: true })
export const ProfilePinnedAndCleanupOn = at(['Automation'], async (p) => {
  await radioChecked(await groupOf(p, 'Notify'), 'Muted')
  await radioChecked(await groupOf(p, 'Incognito'), 'No scrobble')
  await expect(p.getByText("Reading counts in your stats but isn't sent to your trackers.")).toBeVisible()
}, { upgradeProfileId: 2, readFileCleanup: 'On', readFileCleanupActive: true, incognito: 'ScrobbleOnly', notificationMode: 'Muted', monitorMode: 'MainOnly' })
export const ArchivedSourceToolsOff = at([], async (p, c) => {
  await seeRole(p, 'menuitem', 'Restore to library')
  await seeText(p, 'Restore the series to use its sources')
  await clickRole(p, c.userEvent, 'menuitem', 'Automation')
  await isDisabled(await groupOf(p, 'Monitor'), 'menuitemradio', 'Smart')
  await expect(p.getByText('Restore the series to use its sources')).toBeVisible()
}, { archived: true, sourceToolsDisabledReason: 'Restore the series to use its sources' })
export const OfflineSaving = clickTriggers(['This device'], 'Save unread chapters for offline', (a) => a.onSaveUnreadOffline, {
  offlineSaved: 12, onSaveUnreadOffline: fn(), onRemoveOffline: fn(),
})
export const RefreshRunning = at([], async (p, c) => {
  await isDisabled(p, 'menuitem', 'Refresh chapters')
  await clickRole(p, c.userEvent, 'menuitem', 'Edit metadata')
  await calledTimes(c.args.onEditMetadata, 1)
}, { refreshingChapters: true })
export const GroupBusy = at([], async () => {
  await waitFor(() => expect(document.querySelectorAll('.status-dot[data-live]').length).toBeGreaterThan(0))
}, { rescanning: true })
export const ScanlationGroups = clickTriggers(['Automation'], 'Scanlation groups...', (a) => a.onScanlationGroups, { onScanlationGroups: fn() })
export const ScanlationGroupsHiddenWithoutAChoice = at(['Automation'], async (p) => {
  await expect((await p.findAllByRole('menuitemradio', { name: /^All/ })).length).toBeGreaterThan(0)
  await noRole(p, 'menuitem', 'Scanlation groups...')
})
