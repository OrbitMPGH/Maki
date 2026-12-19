import { http, HttpResponse } from 'msw'
import type { LibrarySettings } from '../../../src/api/hooks'
import type { IgnoredImportFolder, ImportBatch, ImportCandidateKind, ImportPlan, ImportUndoOutcome } from '../../../src/api/libraryImport'
import type { MetadataSearchResult } from '../../../src/api/types'
import { api, daysAgo, emptyApi, getRoutes, hoursAgo } from '../api'
import { metadataHit, rootFolders } from './common'

export interface ScanCandidateFixture {
  folderName: string
  cleanedTitle: string
  comicCount: number
  recognizedCount: number
  matches: MetadataSearchResult[]
  existingSeriesId: number | null
  kind: ImportCandidateKind
}

export const starlitFerry = metadataHit('mb-30011', 'Starlit Ferry', 2023, 'Ongoing', 41)
export const mothOrchard = metadataHit('mb-30012', 'Moth Orchard', 2020, 'Completed', 88)

export const scanCandidates: ScanCandidateFixture[] = [
  { folderName: 'Starlit Ferry (2023) [Digital]', cleanedTitle: 'Starlit Ferry', comicCount: 41, recognizedCount: 41, matches: [starlitFerry, metadataHit('mb-30013', 'Starlit Ferry: Night Crossing', 2024, 'Hiatus', 9)], existingSeriesId: null, kind: 'new' },
  { folderName: 'Moth Orchard', cleanedTitle: 'Moth Orchard', comicCount: 88, recognizedCount: 80, matches: [mothOrchard], existingSeriesId: null, kind: 'new' },
  { folderName: 'Tidewater Almanac vol 1-8 (Maki Scans)', cleanedTitle: 'Tidewater Almanac', comicCount: 8, recognizedCount: 8, matches: [metadataHit('mb-30014', 'Tidewater Almanac', 2021, 'Completed', 8)], existingSeriesId: null, kind: 'new' },
  { folderName: 'clockwork tea house', cleanedTitle: 'clockwork tea house', comicCount: 12, recognizedCount: 12, matches: [metadataHit('10007', 'Clockwork Tea House', 2021, 'Completed', 120)], existingSeriesId: 7, kind: 'inLibrary' },
  { folderName: 'Lantern Keepers', cleanedTitle: 'Lantern Keepers', comicCount: 6, recognizedCount: 6, matches: [metadataHit('10009', 'Lantern Keepers', 2018, 'Completed', 60)], existingSeriesId: 9, kind: 'restore' },
  { folderName: 'zz_unsorted_scans_2019', cleanedTitle: 'zz unsorted scans 2019', comicCount: 3, recognizedCount: 0, matches: [], existingSeriesId: null, kind: 'new' },
]

export const ignoredFolders: IgnoredImportFolder[] = [
  { id: 1, folderName: 'Extras and bonus pages', createdAt: daysAgo(20) },
  { id: 2, folderName: '_unsorted', createdAt: daysAgo(3) },
  { id: 3, folderName: 'Backups from the old NAS, do not touch', createdAt: hoursAgo(30) },
]

export const libraryImportSettings: LibrarySettings = {
  writeComicInfo: true, folderNamingMode: 'rename', seriesFolderFormat: '{Series TitleYear}',
  chapterFormat: '{Series Title} - Ch.{Chapter}', renameImportedFiles: true,
}

type PlanFile = NonNullable<ImportPlan['files']>[number]
const pf = (name: string, source: string, size: number, over: Partial<PlanFile> = {}): PlanFile => ({
  name, source, entry: null, kind: 'cbz', action: 'register', aside: null, size,
  number: null, volume: null, volumeEnd: null, chapters: null, unlinked: null, loneFile: false, ...over,
})

export const importPlans = (items: { folderName: string; metadataProviderId: string }[]): ImportPlan[] =>
  items.map((i, index): ImportPlan =>
    index === 1
      ? { folderName: i.folderName, error: 'The folder holds no readable comic files.', seriesTitle: null, existingSeriesId: null, folderAction: 'keep', targetFolderName: null, seriesFolderName: null, linkDeferred: false, files: null, skipped: null, writesCover: false, kind: 'new' }
      : {
          folderName: i.folderName, error: null, seriesTitle: 'Starlit Ferry', existingSeriesId: null,
          folderAction: 'rename', targetFolderName: 'Starlit Ferry (2023)', seriesFolderName: 'Starlit Ferry (2023)',
          linkDeferred: true, writesCover: true, kind: 'new',
          files: [
            pf('Starlit Ferry - Ch.1.cbz', 'Ch 001.cbz', 24_000_000, { number: '1' }),
            pf('Starlit Ferry - Ch.2.cbz', 'ch2.zip', 22_500_000, { kind: 'zip', action: 'build', number: '2' }),
            pf('Starlit Ferry - Vol.1-2.cbz', 'Vol 1-2 raw pages', 310_000_000, { kind: 'looseImages', action: 'build', volume: 1, volumeEnd: 2 }),
            pf('Starlit Ferry - Ch.9.cbz', 'broken.cbz', 19_000_000, { action: 'rebuildInPlace', aside: 'broken.cbz.bak', number: '9', unlinked: 'noMatchingChapter' }),
            pf('Starlit Ferry - Special.pdf', 'omake.pdf', 8_000_000, { kind: 'pdf', loneFile: true }),
          ],
          skipped: [{ name: 'Thumbs.db.cbz', reason: 'unreadable' }, { name: 'Ch 003 (copy).cbz', reason: 'duplicate' }],
        },
  )

export const importPlansLinked = (items: { folderName: string; metadataProviderId: string }[]): ImportPlan[] =>
  items.map((i) => ({
    folderName: i.folderName, error: null, seriesTitle: 'Clockwork Tea House', existingSeriesId: 7,
    folderAction: 'merge', targetFolderName: 'Clockwork Tea House (2021)', seriesFolderName: 'Clockwork Tea House (2021)',
    linkDeferred: false, writesCover: false, kind: 'inLibrary',
    files: [
      pf('Clockwork Tea House - Ch.1.cbz', '.', 21_000_000, { action: 'useExisting', number: '1', chapters: ['1'] }),
      pf('Clockwork Tea House - Ch.2-14.cbz', '.', 190_000_000, { number: '2', chapters: Array.from({ length: 13 }, (_, n) => String(n + 2)) }),
    ],
    skipped: [{ name: 'Ch 15.cbz', reason: 'leftBehind' }],
  }))

export const importPlansRestore = (items: { folderName: string; metadataProviderId: string }[]): ImportPlan[] =>
  items.map((i) => ({
    folderName: i.folderName, error: null, seriesTitle: 'Lantern Keepers', existingSeriesId: 9,
    folderAction: 'keep', targetFolderName: 'Lantern Keepers', seriesFolderName: 'Lantern Keepers',
    linkDeferred: false, writesCover: false, kind: 'restore',
    files: [pf('Lantern Keepers - Ch.1.cbz', 'Lantern Keepers - Ch.1.cbz', 18_000_000, { number: '1', chapters: ['1'] })],
    skipped: null,
  }))

type BatchFolder = ImportBatch['folders'][number]
const bf = (id: number, originalFolderName: string, folderName: string, seriesTitle: string, over: Partial<BatchFolder> = {}): BatchFolder => ({
  id, originalFolderName, folderName, seriesId: null, seriesTitle, createdSeries: true, folderAction: 'rename',
  fileCount: 0, builtCount: 0, undoneAt: null, linkPending: false, seriesGone: false, diskPending: false, ...over,
})

export const batches: ImportBatch[] = [
  {
    batchId: 'batch-a', rootFolderId: 1, createdAt: hoursAgo(5),
    folders: [
      bf(11, 'Starlit Ferry (2023) [Digital]', 'Starlit Ferry (2023)', 'Starlit Ferry', { seriesId: 13, fileCount: 41, builtCount: 3, linkPending: true }),
      bf(12, 'clockwork tea house', 'Clockwork Tea House (2021)', 'Clockwork Tea House', { seriesId: 7, createdSeries: false, folderAction: 'merge', fileCount: 12 }),
      bf(13, 'Orchard Moths [Retail]', 'Orchard Moths', 'Orchard Moths', { seriesId: 14, folderAction: 'keep', fileCount: 88, undoneAt: hoursAgo(4), diskPending: true }),
    ],
  },
  {
    batchId: 'batch-b', rootFolderId: 1, createdAt: daysAgo(9),
    folders: [bf(21, 'Tidewater Almanac vol 1-8 (Maki Scans)', 'Tidewater Almanac (2021)', 'Tidewater Almanac', { fileCount: 8, seriesGone: true })],
  },
]

export const importHandlers = [
  ...getRoutes({
    '/rootfolder': rootFolders, '/settings/library': libraryImportSettings,
    '/libraryimport/scan': scanCandidates, '/libraryimport/ignored': ignoredFolders, '/libraryimport/batches': batches,
  }),
  http.post(api('/libraryimport/import'), async ({ request }) => {
    const body = (await request.json()) as { items: { folderName: string }[] }
    return HttpResponse.json(
      body.items.map((i, index) =>
        index === 1
          ? { folderName: i.folderName, success: false, error: 'The folder is read-only, nothing was changed.', seriesId: null, newFolderName: null, filesLinked: 0, filesUnrecognized: 0, filesAdded: 0, linkPending: false }
          : {
              folderName: i.folderName, success: true, error: null, seriesId: 13 + index,
              newFolderName: index === 0 ? 'Starlit Ferry (2023)' : 'Tidewater Almanac (2021)',
              filesLinked: 0, filesUnrecognized: 0, filesAdded: 41, linkPending: true,
              warnings: index === 0 ? ['Cover could not be downloaded, using the first page instead.'] : null,
              skipped: index === 0 ? [{ name: 'Ch 003 (copy).cbz', reason: 'duplicate' }] : null,
            },
      ),
    )
  }),
  http.post(api('/libraryimport/plan'), async ({ request }) =>
    HttpResponse.json(importPlans(((await request.json()) as { items: { folderName: string; metadataProviderId: string }[] }).items)),
  ),
  emptyApi('post', '/libraryimport/ignored'),
  emptyApi('delete', '/libraryimport/ignored/:id'),
  http.post(api('/libraryimport/batches/folders/:id/undo'), ({ params }) =>
    HttpResponse.json({ id: Number(params.id), folderName: 'Starlit Ferry (2023) [Digital]', undone: true, error: null, warnings: null } satisfies ImportUndoOutcome),
  ),
  http.post(api('/libraryimport/batches/:batchId/undo'), () =>
    HttpResponse.json([
      { id: 11, folderName: 'Starlit Ferry (2023) [Digital]', undone: true, error: null, warnings: null },
      { id: 12, folderName: 'clockwork tea house', undone: false, error: 'The series has been read since, so it cannot be undone.', warnings: null },
    ] satisfies ImportUndoOutcome[]),
  ),
  http.get(api('/libraryimport/resolve'), ({ request }) => {
    const value = new URL(request.url).searchParams.get('value') ?? ''
    if (value.includes('nope')) return HttpResponse.json({ code: 'error.import.unresolved', error: 'No series matches that id or link.' }, { status: 404 })
    return HttpResponse.json(metadataHit('mb-30030', 'Paper Crane Cartel', 2019, 'Completed', 54))
  }),
  http.get(api('/search/metadata'), ({ request }) => {
    if ((new URL(request.url).searchParams.get('query') ?? '').toLowerCase().includes('nothing')) return HttpResponse.json([])
    return HttpResponse.json([
      metadataHit('mb-30020', 'Paper Crane Cartel', 2019, 'Completed', 54),
      metadataHit('mb-30021', 'Paper Crane Cartel: Second Flight', 2022, 'Ongoing', 17),
      metadataHit('mb-30022', 'Cartel of the Crane Court', null, 'Hiatus'),
    ])
  }),
]
