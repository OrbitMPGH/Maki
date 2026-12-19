import type { ComponentType } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { failApi, getJson } from '../../../.storybook/mocks/api'
import * as d from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, isChecked, isDisabled, isEnabled, noRole, noText, openDialog, phoneViewport, rolePlay, seeRole,
  seeText, textPlay, withMaxWidth, type TextMatch,
} from '../../../.storybook/storyHelpers'
import {
  CreditScanSection, LibraryFilesSection, MetadataSection, NameParsingSection, NamingSection, NewSeriesDefaultsSection,
  RecommendationIndexSection, RecycleBinSection, RootFoldersSection, WatermarkSection,
} from './LibraryCards'

const meta = {
  component: RootFoldersSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof RootFoldersSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const make = (Comp?: ComponentType) => (fn: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(Comp ? { render: () => <Comp /> } : {}),
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await fn(ctx) },
})
async function visibleDialog(el: HTMLElement) {
  const dlg = await bodyOf(el).findByRole('dialog')
  await waitFor(() => expect(dlg).toBeVisible())
  return within(dlg)
}

const rf = make()
export const RootFolders = rf(async ({ canvas }) => {
  await seeText(canvas, '/library/manga', 'Inaccessible')
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Remove root folder' })).toHaveLength(3))
})
export const RootFoldersLongPathOnPhone: Story = {
  parameters: {
    ...phoneViewport.parameters,
    msw: settingsMsw(getJson('/rootfolder', [
      { id: 1, path: 'C:\\Users\\reader\\Documents\\Comics\\Maki\\library-shelf\\manga', freeSpace: 842_000_000_000, accessible: true },
    ])),
  },
  globals: phoneViewport.globals,
  play: async ({ canvas, canvasElement }) => {
    const remove = await canvas.findByRole('button', { name: 'Remove root folder' })
    const edge = canvasElement.querySelector('.settings-row')!.getBoundingClientRect().right
    await waitFor(() => expect(canvasElement.querySelector('.mono-value')!.getBoundingClientRect().right).toBeLessThanOrEqual(edge))
    await expect(remove.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    await expect(canvas.getByRole('button', { name: /^Copy C:\\Users/ }).getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    const head = canvasElement.querySelector<HTMLElement>('.mono-value-head')!
    const tail = head.nextElementSibling as HTMLElement
    await expect(head.scrollWidth).toBeGreaterThan(head.clientWidth)
    await expect(tail.scrollWidth).toBeLessThanOrEqual(tail.clientWidth)
  },
}
export const RootFoldersEmpty = rf(async ({ canvas }) => {
  await seeRole(canvas, 'textbox', 'Path')
  await noRole(canvas, 'table')
}, getJson('/rootfolder', []))
export const RootFolderAdd = rf(async ({ canvas, userEvent }) => {
  const path = await canvas.findByRole('textbox', { name: 'Path' })
  await userEvent.type(path, '/library/new-shelf')
  await clickBtn(canvas, userEvent, 'Add')
  await waitFor(() => expect(path).toHaveValue(''))
})
export const RootFolderBrowse = rf(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Browse')
  const dlg = await visibleDialog(canvasElement)
  for (const dir of ['data', 'media', 'manga']) await clickBtn(dlg, userEvent, dir)
  await waitFor(() => expect(dlg.getByRole('textbox', { name: 'Folder path' })).toHaveValue('/data/media/manga'))
  await seeText(dlg, 'No folders in here.')
  await clickBtn(dlg, userEvent, 'Use this folder')
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Path' })).toHaveValue('/data/media/manga'))
})
export const RootFolderBrowseMissing = rf(async ({ canvas, canvasElement, userEvent }) => {
  await userEvent.type(await canvas.findByRole('textbox', { name: 'Path' }), '/nope')
  await clickBtn(canvas, userEvent, 'Browse')
  const dlg = await visibleDialog(canvasElement)
  await seeText(dlg, 'Folder does not exist: /nope')
  await clickBtn(dlg, userEvent, 'Go back')
  await seeRole(dlg, 'button', 'library')
})
export const RootFolderAddRejected = rf(async ({ canvas, userEvent }) => {
  const path = await canvas.findByRole('textbox', { name: 'Path' })
  await userEvent.type(path, '/nope')
  await clickBtn(canvas, userEvent, 'Add')
  await waitFor(() => expect(path).toHaveValue('/nope'))
}, failApi('post', '/rootfolder', 400, 'That folder does not exist or Maki cannot write to it.'))
export const RootFolderRemoveConfirm = rf(async ({ canvas, canvasElement, userEvent }) => {
  await userEvent.click((await canvas.findAllByRole('button', { name: 'Remove root folder' }))[0])
  const dlg = await visibleDialog(canvasElement)
  await expect(await dlg.findByRole('button', { name: 'Copy /library/manga' })).toBeInTheDocument()
  await seeRole(dlg, 'button', 'Remove folder')
})

const metaCard = make(MetadataSection)
export const Metadata = metaCard(async ({ canvas }) => {
  await seeText(canvas, /Snapshot on disk: 1.7 GB/)
  await noRole(canvas, 'switch', /local MangaBaka database/)
})
export const MetadataDownloading = metaCard(
  ({ canvas }) => isDisabled(canvas, 'button', 'Refresh now'),
  getJson('/settings/metadata/dump-progress', d.dumpProgressDownloading),
)
export const MetadataNoSnapshotYet = metaCard(
  textPlay('No snapshot downloaded yet'),
  getJson('/settings/metadata', { dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false }),
)
export const MetadataLastDownloadFailed = metaCard(
  textPlay(/Last download failed: The server closed the connection/),
  getJson('/settings/metadata/dump-progress', { ...d.dumpProgressDownloading, running: false, lastError: 'The server closed the connection' }),
)
export const MetadataRefreshNow = metaCard(async ({ canvas, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Refresh now')
  await seeText(bodyOf(), /Refresh started/)
})

const recs = make(RecommendationIndexSection)
export const RecommendationIndex = recs(({ canvas }) => isChecked(canvas, 'switch', /^Semantic search and recommendations/))
export const RecommendationIndexBuilding = recs(
  rolePlay('progressbar'),
  getJson('/settings/recommendations', { ...d.recommendationIndex, running: true, phase: 'embedding', scanned: 61_000, embedded: 61_000, estimatedSecondsRemaining: 540 }),
)
export const RecommendationIndexOff = recs(
  ({ canvas }) => isChecked(canvas, 'switch', /^Semantic search and recommendations/, false),
  getJson('/settings/recommendations', { ...d.recommendationIndex, embeddingModel: 'off', vectorCount: 0 }),
)

const defaults = make(NewSeriesDefaultsSection)
export const NewSeriesDefaults = defaults(async ({ canvas }) => {
  for (const [group, choice] of [['Incognito for Pornographic', 'Full'], ['Incognito for Safe', 'Off'], ['Monitoring', 'Smart']]) {
    await isChecked(within(await canvas.findByRole('radiogroup', { name: group })), 'radio', choice)
  }
})
export const NewSeriesDefaultsSkipSpecials = defaults(
  ({ canvas }) => isChecked(canvas, 'switch', /^Skip specials/),
  getJson('/settings/monitoring', { unmonitorSpecials: true, defaultMode: 'All' }),
)

export const LibraryFiles = make(LibraryFilesSection)(async ({ canvas, userEvent }) => {
  const cover = await canvas.findByRole('switch', { name: /^Save a cover.jpg/ })
  await waitFor(() => expect(cover).not.toBeChecked())
  await userEvent.click(cover)
  await waitFor(() => expect(cover).toBeChecked())
})
export const CreditScan = make(CreditScanSection)(async ({ canvas, userEvent }) => {
  const scan = await canvas.findByRole('switch', { name: /^Find credit pages in the background/ })
  await waitFor(() => expect(scan).toBeEnabled())
  await waitFor(() => expect(scan).not.toBeChecked())
  await userEvent.click(scan)
  await waitFor(() => expect(scan).toBeChecked())
})

const naming = make(NamingSection)
export const Naming = naming(async ({ canvas, canvasElement, userEvent }) => {
  await seeText(canvas, 'Example: Lanterns Over Kasumi (2021)')
  await userEvent.type(await canvas.findByRole('textbox', { name: /Chapter title format/ }), 'Chapter {{Chapter Number}')
  await expect(await canvas.findByText('Titled: Chapter 24', {}, { timeout: 4000 })).toBeVisible()
  await seeText(canvas, 'Untitled: Chapter 24', 'One-shot: The One-Shot')
  await clickBtn(canvas, userEvent, 'Chapter title format tokens')
  const dlg = await visibleDialog(canvasElement)
  await seeRole(dlg, 'button', '{Series Title}')
  await noRole(dlg, 'button', '{Source}')
  await clickBtn(dlg, userEvent, 'Done')
  await clickBtn(canvas, userEvent, /^Folders on import.*Rename the folder/)
  await isChecked(canvas, 'radio', /^Rename the folder/)
  await isChecked(canvas, 'radio', /^Keep the name for everything/, false)
  await waitFor(() => expect(canvas.getByRole('radio', { name: /^Rename the folder/ })).toHaveAttribute('tabindex', '0'))
  await expect(canvas.getByRole('radio', { name: /^Keep the name for everything/ })).toHaveAttribute('tabindex', '-1')
  canvas.getByRole('radio', { name: /^Rename the folder/ }).focus()
  await userEvent.keyboard('{ArrowDown}')
  await waitFor(() => expect(canvas.getByRole('radio', { name: /^Keep the name, new downloads elsewhere/ })).toHaveFocus())
})
export const NamingInvalidFormat = naming(async ({ canvas, userEvent }) => {
  const folder = await canvas.findByRole('textbox', { name: 'Series folder format' })
  await waitFor(() => expect(folder).toHaveValue('{Series TitleYear}'))
  await userEvent.clear(folder)
  await userEvent.type(folder, '{{Series Title')
  await expect(await canvas.findByText('The token is not closed.', {}, { timeout: 4000 })).toBeVisible()
})
export const NamingRenameAllConfirm = naming(async ({ canvas, canvasElement, userEvent }) => {
  await isEnabled(canvas, 'button', 'Rename every series to current format')
  await clickBtn(canvas, userEvent, 'Rename every series to current format')
  await seeRole(await visibleDialog(canvasElement), 'button', 'Rename all')
})

const parsing = make(NameParsingSection)
export const NameParsing = parsing(async ({ canvas, userEvent }) => {
  await seeText(canvas, /^Fran/)
  const modal = await openDialog(canvas, userEvent, 'Choose languages', 'File name parsing')
  await seeText(modal, 'Chapitre, Ch')
  await isChecked(modal, 'checkbox', /^Fran/)
  await isChecked(modal, 'checkbox', 'Deutsch', false)
})
export const NameParsingToggle = parsing(async ({ canvas, userEvent }) => {
  await seeText(canvas, 'No other languages')
  const modal = await openDialog(canvas, userEvent, 'Choose languages', 'File name parsing')
  const spanish = await modal.findByRole('checkbox', { name: /^Espa/ })
  await userEvent.click(spanish)
  await expect(spanish).toBeInTheDocument()
}, getJson('/settings/nameparsing', { ...d.nameParsing, languages: [] }))

const bin = make(RecycleBinSection)
export const RecycleBinWithFiles = bin(async ({ canvas, canvasElement, userEvent }) => {
  await seeText(canvas, '3 files, 312 MB')
  await noText(canvas, 'Lanterns Over Kasumi - c131.cbz')
  await clickBtn(canvas, userEvent, 'Open recycle bin')
  await seeText(await visibleDialog(canvasElement), 'Lanterns Over Kasumi - c131.cbz')
})
export const RecycleBinEmpty = bin(
  textPlay('The recycle bin is empty.'),
  getJson('/recyclebin', { ...d.recycleBin, entries: [], totalBytes: 0 }),
)
export const RecycleBinNonAdmin: Story = {
  ...bin(async ({ canvas }) => {
    await seeText(canvas, '3 files, 312 MB')
    await noRole(canvas, 'textbox', /Keep deleted files/)
  }),
  parameters: { auth: 'reader' },
}
export const RecycleBinRetentionEdit = bin(async ({ canvas, userEvent }) => {
  const days = await canvas.findByRole('textbox', { name: /Keep deleted files/ })
  await userEvent.clear(days)
  await userEvent.type(days, '30')
  await seeText(canvas, 'Unsaved')
})

const wm = (over: Record<string, unknown>, ...texts: TextMatch[]): Story => make(WatermarkSection)(
  textPlay(...texts),
  getJson('/settings/watermarks', { enabled: true, series: 0, files: 0, searched: 0, total: 0, working: null, idle: false, ...over }),
)
export const WatermarksSearching = wm(
  { series: 3, files: 142, searched: 1204, total: 5318, working: { series: 'Tower of the Pale Moon', phase: 'searching', file: 7, files: 31, holding: false } },
  '1,204 of 5,318 chapter files searched', 'File 7 of 31 in Tower of the Pale Moon',
)
export const WatermarksLearning = wm(
  { searched: 212, total: 5318, working: { series: 'Tower of the Pale Moon', phase: 'learning', file: 0, files: 0, holding: false } },
  'Learning the stamp of Tower of the Pale Moon', 'No watermark found yet.',
)
export const WatermarksHolding = wm(
  { searched: 212, total: 5318, working: { series: 'Tower of the Pale Moon', phase: 'searching', file: 2, files: 31, holding: true } },
  'Waiting while pages are read or enhanced: Tower of the Pale Moon',
)
export const WatermarksDone = wm(
  { series: 4, files: 188, searched: 5318, total: 5318, idle: true },
  'Every chapter file has been searched. New files are searched as they arrive.',
)
export const WatermarksRetryLater = wm(
  { searched: 5310, total: 5318, idle: true },
  '8 chapter files could not be searched yet and are tried again later.',
)
