import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith } from '../../../.storybook/mocks/api'
import {
  dumpProgressDownloading,
  nameParsing,
  recommendationIndex,
  recycleBin,
} from '../../../.storybook/mocks/settings/data'
import { expectSaveAndUndo, storedRecord } from '../../../.storybook/mocks/settings/record'
import type { LibrarySettings, MonitoringSettings } from '../../api/hooks'
import {
  LibraryFilesSection,
  CreditScanSection,
  MetadataSection,
  NameParsingSection,
  NamingSection,
  NewSeriesDefaultsSection,
  RecommendationIndexSection,
  RecycleBinSection,
  RootFoldersSection,
  WatermarkSection,
} from './LibraryCards'

const meta = {
  component: RootFoldersSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof RootFoldersSection>

export default meta
type Story = StoryObj<typeof meta>

// Every value differs from its default, so a field lost on the way shows in the request.
const library = storedRecord('/settings/library', {
  writeComicInfo: false,
  folderNamingMode: 'keep-original',
  incognitoByRating: { safe: 'ScrobbleOnly', suggestive: 'Full', erotica: 'Off', pornographic: 'ScrobbleOnly' },
  writeCoverToFolder: true,
  seriesFolderFormat: '{Series Title}',
  chapterFormat: '{Series Title} {Chapter:000}',
  chapterTitleFormat: '{Chapter Title}',
  renameImportedFiles: false,
  newSeriesMonitorMode: 'MainOnly',
} satisfies LibrarySettings)
const monitoring = storedRecord('/settings/monitoring', {
  unmonitorSpecials: true,
  defaultMode: 'MainOnly',
  skipChapterZero: true,
} satisfies MonitoringSettings)
const withLibrary = {
  parameters: { msw: settingsMsw(...library.handlers, ...monitoring.handlers) },
  beforeEach: () => {
    library.reset()
    monitoring.reset()
  },
}

async function dialogOf(body: HTMLElement) {
  const dialog = await within(body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

export const RootFolders: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('/library/manga')).toBeVisible()
    await expect(await canvas.findByText('Inaccessible')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Edit root folder' })).toHaveLength(3))
  },
}

/** A long path on a phone loses its middle and keeps its copy button inside the row. */
export const RootFoldersLongPathOnPhone: Story = {
  parameters: {
    viewport: { defaultViewport: 'mobile1' },
    msw: settingsMsw(
      http.get(api('/rootfolder'), () =>
        HttpResponse.json([
          { id: 1, path: 'C:\\Users\\reader\\Documents\\Comics\\Maki\\library-shelf\\manga', freeSpace: 842_000_000_000, accessible: true },
        ]),
      ),
    ),
  },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement }) => {
    const edit = await canvas.findByRole('button', { name: 'Edit root folder' })
    const edge = canvasElement.querySelector('.settings-row')!.getBoundingClientRect().right
    await waitFor(() => expect(canvasElement.querySelector('.mono-value')!.getBoundingClientRect().right).toBeLessThanOrEqual(edge))
    await expect(edit.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    const copy = canvas.getByRole('button', { name: /^Copy C:\\Users/ })
    await expect(copy.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    // The head gives way and the tail stays whole: the middle is what goes.
    const head = canvasElement.querySelector<HTMLElement>('.mono-value-head')!
    const tail = head.nextElementSibling as HTMLElement
    await expect(head.scrollWidth).toBeGreaterThan(head.clientWidth)
    await expect(tail.scrollWidth).toBeLessThanOrEqual(tail.clientWidth)
  },
}

export const RootFoldersEmpty: Story = {
  parameters: { msw: settingsMsw(http.get(api('/rootfolder'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('textbox', { name: 'Path' })).toBeVisible()
    await expect(canvas.queryByRole('table')).toBeNull()
  },
}

export const RootFolderAdd: Story = {
  play: async ({ canvas, userEvent }) => {
    const path = await canvas.findByRole('textbox', { name: 'Path' })
    await userEvent.type(path, '/library/new-shelf')
    await userEvent.click(await canvas.findByRole('button', { name: 'Add' }))
    await waitFor(() => expect(path).toHaveValue(''))
  },
}

export const RootFolderBrowse: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Browse' }))
    const dialog = await dialogOf(canvasElement.ownerDocument.body)
    await userEvent.click(await dialog.findByRole('button', { name: 'data' }))
    await userEvent.click(await dialog.findByRole('button', { name: 'media' }))
    await userEvent.click(await dialog.findByRole('button', { name: 'manga' }))
    await waitFor(() => expect(dialog.getByRole('textbox', { name: 'Folder path' })).toHaveValue('/data/media/manga'))
    await expect(await dialog.findByText('No folders in here.')).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'Use this folder' }))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Path' })).toHaveValue('/data/media/manga'))
  },
}

export const RootFolderBrowseMissing: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Path' }), '/nope')
    await userEvent.click(await canvas.findByRole('button', { name: 'Browse' }))
    const dialog = await dialogOf(canvasElement.ownerDocument.body)
    await expect(await dialog.findByText('Folder does not exist: /nope')).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'Go back' }))
    await expect(await dialog.findByRole('button', { name: 'library' })).toBeVisible()
  },
}

export const RootFolderAddRejected: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/rootfolder'), () => failWith(400, 'That folder does not exist or Maki cannot write to it.'))),
  },
  play: async ({ canvas, userEvent }) => {
    const path = await canvas.findByRole('textbox', { name: 'Path' })
    await userEvent.type(path, '/nope')
    await userEvent.click(await canvas.findByRole('button', { name: 'Add' }))
    await waitFor(() => expect(path).toHaveValue('/nope'))
  },
}

export const RootFolderRemoveConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const [first] = await canvas.findAllByRole('button', { name: 'Edit root folder' })
    await userEvent.click(first)
    const editor = await dialogOf(canvasElement.ownerDocument.body)
    await userEvent.click(await editor.findByRole('button', { name: 'Remove folder' }))
    const question = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Remove this root folder?' })
    await waitFor(() => expect(question).toBeVisible())
    const dialog = within(question)
    await expect(await dialog.findByRole('button', { name: 'Copy /library/manga' })).toBeInTheDocument()
    await expect(await dialog.findByRole('button', { name: 'Remove folder' })).toBeVisible()
  },
}

export const Metadata: Story = {
  render: () => <MetadataSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Snapshot on disk: 1.7 GB/)).toBeVisible()
    await expect(canvas.queryByRole('switch', { name: /local MangaBaka database/ })).toBeNull()
  },
}

export const MetadataDownloading: Story = {
  render: () => <MetadataSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/metadata/dump-progress'), () => HttpResponse.json(dumpProgressDownloading))),
  },
  play: async ({ canvas }) => {
    const refresh = await canvas.findByRole('button', { name: 'Refresh now' })
    await waitFor(() => expect(refresh).toBeDisabled())
  },
}

export const MetadataNoSnapshotYet: Story = {
  render: () => <MetadataSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/metadata'), () =>
        HttpResponse.json({ dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No snapshot downloaded yet')).toBeVisible()
  },
}

export const MetadataLastDownloadFailed: Story = {
  render: () => <MetadataSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/metadata/dump-progress'), () =>
        HttpResponse.json({ ...dumpProgressDownloading, running: false, lastError: 'The server closed the connection' }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Last download failed: The server closed the connection/)).toBeVisible()
  },
}

export const MetadataRefreshNow: Story = {
  render: () => <MetadataSection />,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Refresh now' }))
    await expect(await within(document.body).findByText(/Refresh started/)).toBeVisible()
  },
}

export const RecommendationIndex: Story = {
  render: () => <RecommendationIndexSection />,
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /^Semantic search and recommendations/ })).toBeChecked())
  },
}

export const RecommendationIndexBuilding: Story = {
  render: () => <RecommendationIndexSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/recommendations'), () =>
        HttpResponse.json({ ...recommendationIndex, running: true, phase: 'embedding', scanned: 61_000, embedded: 61_000, estimatedSecondsRemaining: 540 }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('progressbar')).toBeVisible()
  },
}

export const RecommendationIndexOff: Story = {
  render: () => <RecommendationIndexSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/recommendations'), () => HttpResponse.json({ ...recommendationIndex, embeddingModel: 'off', vectorCount: 0 })),
    ),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Semantic search and recommendations/ })
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

export const NewSeriesDefaults: Story = {
  render: () => <NewSeriesDefaultsSection />,
  play: async ({ canvas }) => {
    const pornographic = await canvas.findByRole('radiogroup', { name: 'Incognito for Pornographic' })
    await waitFor(() => expect(within(pornographic).getByRole('radio', { name: 'Full' })).toBeChecked())
    const safe = canvas.getByRole('radiogroup', { name: 'Incognito for Safe' })
    await waitFor(() => expect(within(safe).getByRole('radio', { name: 'Off' })).toBeChecked())
    const monitoring = canvas.getByRole('radiogroup', { name: 'Monitoring' })
    await waitFor(() => expect(within(monitoring).getByRole('radio', { name: 'Smart' })).toBeChecked())
  },
}

export const NewSeriesDefaultsSkipSpecials: Story = {
  render: () => <NewSeriesDefaultsSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/monitoring'), () => HttpResponse.json({ unmonitorSpecials: true, defaultMode: 'All' }))),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: /^Skip specials/ })
    await waitFor(() => expect(toggle).toBeChecked())
  },
}

/** The server takes a patch here, so only the changed field is sent. */
export const NewSeriesDefaultsSaveAtOnce: Story = {
  render: () => <NewSeriesDefaultsSection />,
  ...withLibrary,
  play: async ({ canvas, userEvent }) => {
    const modes = within(await canvas.findByRole('radiogroup', { name: 'Monitoring' }))
    await waitFor(() => expect(modes.getByRole('radio', { name: 'Main only' })).toBeChecked())
    await userEvent.click(canvas.getByRole('switch', { name: 'Skip chapter 0' }))
    await waitFor(() => expect(monitoring.sent).toEqual([{ skipChapterZero: false }]))
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(monitoring.sent[1]).toEqual({ skipChapterZero: true }))
    await expect(library.sent).toHaveLength(0)
  },
}

/** The rules travel as one block: changing one rating keeps the other three. */
export const IncognitoRuleKeepsTheOthers: Story = {
  render: () => <NewSeriesDefaultsSection />,
  ...withLibrary,
  play: async ({ canvas, userEvent }) => {
    const erotica = within(await canvas.findByRole('radiogroup', { name: 'Incognito for Erotica' }))
    await waitFor(() => expect(erotica.getByRole('radio', { name: 'Off' })).toBeEnabled())
    await userEvent.click(erotica.getByRole('radio', { name: 'Full' }))
    const incognitoByRating = { ...library.seed.incognitoByRating, erotica: 'Full' }
    await expectSaveAndUndo(library, { incognitoByRating }, canvas, userEvent)
  },
}

export const LibraryFiles: Story = {
  render: () => <LibraryFilesSection />,
  ...withLibrary,
  play: async ({ canvas, userEvent }) => {
    const cover = await canvas.findByRole('switch', { name: /^Save a cover.jpg/ })
    await waitFor(() => expect(cover).toBeChecked())
    await userEvent.click(cover)
    await expectSaveAndUndo(library, { writeCoverToFolder: false }, canvas, userEvent)
    await waitFor(() => expect(cover).toBeChecked())
  },
}

export const CreditScan: Story = {
  render: () => <CreditScanSection />,
  play: async ({ canvas, userEvent }) => {
    const scan = await canvas.findByRole('switch', { name: /^Find credit pages in the background/ })
    await waitFor(() => expect(scan).toBeEnabled())
    await waitFor(() => expect(scan).not.toBeChecked())
    await userEvent.click(scan)
    await waitFor(() => expect(scan).toBeChecked())
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(scan).not.toBeChecked())
    await expect(canvas.getByRole('button', { name: 'Release groups Review groups' })).toBeVisible()
  },
}

export const Naming: Story = {
  render: () => <NamingSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Example: Lanterns Over Kasumi (2021)')).toBeVisible()
    const titleInput = await canvas.findByRole('textbox', { name: /Chapter title format/ })
    await userEvent.type(titleInput, 'Chapter {{Chapter Number}')
    await expect(await canvas.findByText('Example: Chapter 24', {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByText('Untitled: Chapter 24')).toBeVisible()
    await expect(await canvas.findByText('One-shot: The One-Shot')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Chapter title format tokens' }))
    const dialog = await dialogOf(canvasElement.ownerDocument.body)
    await expect(await dialog.findByRole('button', { name: '{Series Title}' })).toBeVisible()
    await expect(dialog.queryByRole('button', { name: '{Source}' })).toBeNull()
    await userEvent.click(dialog.getByRole('button', { name: 'Done' }))
    const row = await canvas.findByRole('button', { name: /^Folders on import.*Rename the folder/ })
    await userEvent.click(row)
    await waitFor(() => expect(canvas.getByRole('radio', { name: /^Rename the folder/ })).toBeChecked())
    await expect(canvas.getByRole('radio', { name: /^Keep the name for everything/ })).not.toBeChecked()
    // One tab stop for the choices, and the arrow keys move the pick as in a radio group.
    await waitFor(() => expect(canvas.getByRole('radio', { name: /^Rename the folder/ })).toHaveAttribute('tabindex', '0'))
    await expect(canvas.getByRole('radio', { name: /^Keep the name for everything/ })).toHaveAttribute('tabindex', '-1')
    canvas.getByRole('radio', { name: /^Rename the folder/ }).focus()
    await userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(canvas.getByRole('radio', { name: /^Keep the name, new downloads elsewhere/ })).toHaveFocus())
  },
}

/** Nothing is sent while a format is typed or left, and Save sends the change with the rest of the record. */
export const NamingWaitsForSave: Story = {
  render: () => <NamingSection />,
  ...withLibrary,
  play: async ({ canvas, userEvent }) => {
    const folder = await canvas.findByRole('textbox', { name: 'Series folder format' })
    await waitFor(() => expect(folder).toHaveValue('{Series Title}'))
    await userEvent.type(folder, ' x')
    await userEvent.tab()
    await expect(await canvas.findByText('Series folder format is not saved')).toBeVisible()
    await expect(library.sent).toHaveLength(0)
    await expect(canvas.getByRole('button', { name: 'Rename every series to current format' })).toBeDisabled()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(library.sent).toEqual([{ ...library.seed, seriesFolderFormat: '{Series Title} x' }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

/** The rows under the formats save at once, without the format still being typed. */
export const NamingRowsLeaveTheDraftAlone: Story = {
  render: () => <NamingSection />,
  ...withLibrary,
  play: async ({ canvas, userEvent }) => {
    const chapter = await canvas.findByRole('textbox', { name: 'Chapter file format' })
    await waitFor(() => expect(chapter).toHaveValue('{Series Title} {Chapter:000}'))
    await userEvent.type(chapter, ' x')
    await userEvent.click(canvas.getByRole('switch', { name: 'Rename imported files to the chapter file format' }))
    await expectSaveAndUndo(library, { renameImportedFiles: true }, canvas, userEvent)
    await expect(chapter).toHaveValue('{Series Title} {Chapter:000} x')
    await userEvent.click(canvas.getByRole('button', { name: 'Discard' }))
    await waitFor(() => expect(chapter).toHaveValue('{Series Title} {Chapter:000}'))
  },
}

export const NamingFolders: Story = {
  render: () => <NamingSection />,
  ...withLibrary,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Folders on import.*Keep the name for everything/ }))
    await userEvent.click(await canvas.findByRole('radio', { name: /^Rename the folder/ }))
    await expectSaveAndUndo(library, { folderNamingMode: 'rename' }, canvas, userEvent)
  },
}

export const NamingInvalidFormat: Story = {
  render: () => <NamingSection />,
  play: async ({ canvas, userEvent }) => {
    const folder = await canvas.findByRole('textbox', { name: 'Series folder format' })
    await waitFor(() => expect(folder).toHaveValue('{Series TitleYear}'))
    await userEvent.clear(folder)
    await userEvent.type(folder, '{{Series Title')
    await expect(await canvas.findByText('The token is not closed.', {}, { timeout: 4000 })).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeDisabled())
  },
}

export const NamingRenameAllConfirm: Story = {
  render: () => <NamingSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Rename every series to current format' })
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
    const dialog = await dialogOf(canvasElement.ownerDocument.body)
    await expect(await dialog.findByRole('button', { name: 'Rename all' })).toBeVisible()
  },
}

export const NameParsing: Story = {
  render: () => <NameParsingSection />,
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText(/^Fran/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: /^Also read/ }))
    const modal = within(await within(document.body).findByRole('dialog', { name: 'File name parsing' }))
    await expect(await modal.findByText('Chapitre, Ch')).toBeVisible()
    await waitFor(() => expect(modal.getByRole('checkbox', { name: /^Fran/ })).toBeChecked())
    await waitFor(() => expect(modal.getByRole('checkbox', { name: 'Deutsch' })).not.toBeChecked())
  },
}

const nameParsingSent: string[][] = []

export const NameParsingToggle: Story = {
  render: () => <NameParsingSection />,
  beforeEach: () => {
    nameParsingSent.length = 0
  },
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/nameparsing'), () => HttpResponse.json({ ...nameParsing, languages: [] })),
      http.put(api('/settings/nameparsing'), async ({ request }) => {
        const { languages } = (await request.json()) as { languages: string[] }
        nameParsingSent.push(languages)
        return HttpResponse.json({ ...nameParsing, languages })
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('No other languages')).toBeVisible()
    const alsoRead = await canvas.findByRole('button', { name: /^Also read/ })
    await waitFor(() => expect(alsoRead).toBeEnabled())
    await userEvent.click(alsoRead)
    const modal = within(await within(document.body).findByRole('dialog', { name: 'File name parsing' }))
    const spanish = await modal.findByRole('checkbox', { name: /^Espa/ })
    await userEvent.click(spanish)
    await waitFor(() => expect(nameParsingSent).toEqual([['es']]))
    await userEvent.click(await modal.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(nameParsingSent[1]).toEqual([]))
    await waitFor(() => expect(modal.getByRole('button', { name: 'Done' })).toHaveFocus())
  },
}

export const RecycleBinWithFiles: Story = {
  render: () => <RecycleBinSection />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('3 files, 312 MB')).toBeVisible()
    await expect(canvas.queryByText('Lanterns Over Kasumi - c131.cbz')).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: /^Deleted files/ }))
    const dialog = await dialogOf(canvasElement.ownerDocument.body)
    await expect(await dialog.findByText('Lanterns Over Kasumi - c131.cbz')).toBeVisible()
  },
}

export const RecycleBinEmpty: Story = {
  render: () => <RecycleBinSection />,
  parameters: {
    msw: settingsMsw(http.get(api('/recyclebin'), () => HttpResponse.json({ ...recycleBin, entries: [], totalBytes: 0 }))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The recycle bin is empty.')).toBeVisible()
  },
}

export const RecycleBinNonAdmin: Story = {
  render: () => <RecycleBinSection />,
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('3 files, 312 MB')).toBeVisible()
    await expect(canvas.queryByRole('textbox', { name: /Keep deleted files/ })).toBeNull()
  },
}

export const RecycleBinRetentionEdit: Story = {
  render: () => <RecycleBinSection />,
  play: async ({ canvas, userEvent }) => {
    const days = await canvas.findByRole('textbox', { name: /Keep deleted files/ })
    await userEvent.clear(days)
    await userEvent.type(days, '30')
    await expect(await canvas.findByText('Keep deleted files (days) is not saved')).toBeVisible()
  },
}

const watermarks = (over: Record<string, unknown>) =>
  settingsMsw(
    http.get(api('/settings/watermarks'), () =>
      HttpResponse.json({ enabled: true, series: 0, files: 0, searched: 0, total: 0, working: null, idle: false, ...over }),
    ),
  )

export const WatermarksSaveAtOnce: Story = {
  render: () => <WatermarkSection />,
  play: async ({ canvas, userEvent }) => {
    const remove = await canvas.findByRole('switch', { name: 'Remove aggregator watermarks' })
    await waitFor(() => expect(remove).toBeEnabled())
    await userEvent.click(remove)
    await expect(await canvas.findByRole('button', { name: 'Undo' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull()
  },
}

export const WatermarksSearching: Story = {
  render: () => <WatermarkSection />,
  parameters: {
    msw: watermarks({
      series: 3,
      files: 142,
      searched: 1204,
      total: 5318,
      working: { series: 'Tower of the Pale Moon', file: 7, files: 31, holding: false },
    }),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1,204 of 5,318 chapter files searched')).toBeVisible()
    await expect(canvas.getByText('File 7 of 31 in Tower of the Pale Moon')).toBeVisible()
  },
}

export const WatermarksOpening: Story = {
  render: () => <WatermarkSection />,
  parameters: {
    msw: watermarks({
      searched: 212,
      total: 5318,
      working: { series: 'Tower of the Pale Moon', file: 0, files: 0, holding: false },
    }),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Searching Tower of the Pale Moon')).toBeVisible()
    await expect(canvas.getByText('No watermark found yet.')).toBeVisible()
  },
}

export const WatermarksHolding: Story = {
  render: () => <WatermarkSection />,
  parameters: {
    msw: watermarks({
      searched: 212,
      total: 5318,
      working: { series: 'Tower of the Pale Moon', file: 2, files: 31, holding: true },
    }),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Waiting while pages are read or enhanced: Tower of the Pale Moon')).toBeVisible()
  },
}

export const WatermarksDone: Story = {
  render: () => <WatermarkSection />,
  parameters: { msw: watermarks({ series: 4, files: 188, searched: 5318, total: 5318, idle: true }) },
  play: async ({ canvas }) => {
    await expect(
      await canvas.findByText('Every chapter file has been searched. New files are searched as they arrive.'),
    ).toBeVisible()
  },
}

export const WatermarksRetryLater: Story = {
  render: () => <WatermarkSection />,
  parameters: { msw: watermarks({ searched: 5310, total: 5318, idle: true }) },
  play: async ({ canvas }) => {
    await expect(
      await canvas.findByText('8 chapter files could not be searched yet and are tried again later.'),
    ).toBeVisible()
  },
}
