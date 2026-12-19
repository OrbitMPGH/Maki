import { http, HttpResponse, type HttpHandler } from 'msw'
import type {
  ConnectionName, DiscoverSettings, DownloadClientKindInfo, DumpProgress, LibrarySettings,
  MetadataSettings, MonitoringSettings, RecommendationIndexStatus, SetupStatus, SourceLanguageSettings,
} from '../../../src/api/hooks'
import type { RootFolder } from '../../../src/api/types'
import { api, daysAgo, getRoutes, postJson, putJson } from '../api'
import { uiSettings } from '../shared'
import { browseFoldersHandler } from '../settings/folders'

export const idleDump: DumpProgress = {
  running: false, phase: 'idle', downloadedBytes: 0, totalBytes: null, indexProgress: null,
  bytesPerSecond: null, estimatedSecondsRemaining: null, startedAt: null, finishedAt: null, lastInstalled: false, lastError: null,
}

export const downloadingDump: DumpProgress = {
  ...idleDump, running: true, phase: 'downloading', downloadedBytes: 217_400_000, totalBytes: 348_900_000,
  bytesPerSecond: 4_200_000, estimatedSecondsRemaining: 31, startedAt: daysAgo(0),
}

export const readyIndex: RecommendationIndexStatus = {
  modelPresent: true, dumpPresent: true, vectorCount: 41_820, recommendableTotal: 41_820, running: false, phase: 'idle',
  embedded: 0, scanned: 0, startedAt: null, finishedAt: daysAgo(3), lastEmbedded: 0, lastError: null,
  estimatedSecondsRemaining: null, prebuiltEnabled: true, prebuiltInstalledAt: daysAgo(3), embeddingModel: 'base',
  useFullDump: false, modelSwitching: false, modelSwitchError: null,
}

export const rootFolderFixtures: RootFolder[] = [
  { id: 1, path: '/library/manga', freeSpace: 612_000_000_000, accessible: true },
  { id: 2, path: '/mnt/archive/manhwa', freeSpace: 48_000_000_000, accessible: true },
]

const downloadClientKinds: DownloadClientKindInfo[] = [
  { kind: 'qbittorrent', name: 'qBittorrent', usesUsername: true, defaultUrl: 'http://localhost:8080' },
  { kind: 'transmission', name: 'Transmission', usesUsername: true, defaultUrl: 'http://localhost:9091/transmission' },
  { kind: 'deluge', name: 'Deluge', usesUsername: false, defaultUrl: 'http://localhost:8112' },
]

const emptyConnection = (name: ConnectionName): Record<string, string | null> =>
  name === 'downloadclient' ? { kind: 'qbittorrent', url: null, username: null, password: null, label: null, pathMapFrom: null, pathMapTo: null }
    : name === 'indexer' ? { backend: 'prowlarr', url: null, apiKey: null }
      : name === 'kavita' ? { url: null, apiKey: null, pathMapFrom: null, pathMapTo: null }
        : { url: null }

export interface WizardOptions {
  completed?: boolean
  folders?: RootFolder[]
  dump?: DumpProgress
  recommendations?: Partial<RecommendationIndexStatus>
  metadata?: Partial<MetadataSettings>
  connections?: Partial<Record<ConnectionName, Record<string, string | null>>>
  languages?: SourceLanguageSettings
  language?: string
}

export function wizardHandlers(options: WizardOptions = {}): HttpHandler[] {
  let setup: SetupStatus = { completed: options.completed ?? false }
  let folders = (options.folders ?? []).map((f) => ({ ...f }))
  let nextFolderId = 100
  let library: LibrarySettings = { writeComicInfo: true, folderNamingMode: 'rename', writeCoverToFolder: false, seriesFolderFormat: '{Series TitleYear}', chapterFormat: '{Series Title} - c{Chapter:000}', renameImportedFiles: true }
  let discover: DiscoverSettings = { maxContentRating: 'erotica' }
  let monitoring: MonitoringSettings = { unmonitorSpecials: false, defaultMode: 'All', skipChapterZero: false }
  const metadata: MetadataSettings = { dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false, ...options.metadata }
  let recommendations: RecommendationIndexStatus = { ...readyIndex, ...options.recommendations }
  let languages: SourceLanguageSettings = options.languages ?? { order: ['en', 'es', 'pt-br', 'fr', 'id'], disabled: ['fr', 'id'], available: ['en', 'es', 'pt-br', 'fr', 'id', 'ja'] }
  const connections = Object.fromEntries(
    (['flaresolverr', 'indexer', 'downloadclient', 'kavita'] as ConnectionName[]).map((n) => [n, { ...emptyConnection(n), ...options.connections?.[n] }]),
  ) as Record<ConnectionName, Record<string, string | null>>
  const ui = { ...uiSettings, language: options.language ?? '' }

  const stateHandlers = <T extends object>(path: string, get: () => T, set: (v: T) => void, merge = false): HttpHandler[] => [
    http.get(api(path), () => HttpResponse.json(get())),
    http.put(api(path), async ({ request }) => {
      const next = (await request.json()) as T
      set(merge ? { ...get(), ...next } : next)
      return HttpResponse.json(get())
    }),
  ]

  return [
    browseFoldersHandler,
    ...getRoutes({
      '/settings/ui': ui, '/rootfolder': () => folders, '/settings/metadata': metadata,
      '/settings/metadata/dump-progress': options.dump ?? idleDump, '/settings/recommendations': () => recommendations,
      '/settings/downloadclient/kinds': downloadClientKinds,
    }),
    putJson('/settings/ui'),
    postJson('/settings/metadata/refresh', { started: true, alreadyRunning: false }),
    postJson('/settings/recommendations/prebuilt/download', { installed: false, reason: 'already current', rowCount: null }),
    ...stateHandlers('/settings/setup', () => setup, (v) => { setup = v }),
    ...stateHandlers('/settings/library', () => library, (v) => { library = v }, true),
    ...stateHandlers('/settings/discover', () => discover, (v) => { discover = v }),
    ...stateHandlers('/settings/monitoring', () => monitoring, (v) => { monitoring = v }, true),
    ...stateHandlers('/settings/sources/languages', () => languages, (v) => { languages = v }),
    http.post(api('/rootfolder'), async ({ request }) => {
      const { path } = (await request.json()) as { path: string }
      const folder: RootFolder = { id: nextFolderId++, path, freeSpace: 220_000_000_000, accessible: true }
      folders = [...folders, folder]
      return HttpResponse.json(folder)
    }),
    http.delete(api('/rootfolder/:id'), ({ params }) => {
      folders = folders.filter((f) => f.id !== Number(params.id))
      return new HttpResponse(null, { status: 204 })
    }),
    http.put(api('/settings/recommendations/model'), async ({ request }) => {
      const { model } = (await request.json()) as { model: string }
      recommendations = { ...recommendations, embeddingModel: model }
      return HttpResponse.json({ model, switching: false, reason: '' })
    }),
    ...(['indexer', 'flaresolverr', 'downloadclient', 'kavita'] as ConnectionName[]).flatMap((name) => [
      ...stateHandlers(`/settings/${name}`, () => connections[name], (v) => { connections[name] = v }),
      postJson(`/settings/${name}/test`, { success: true }),
    ]),
  ]
}
