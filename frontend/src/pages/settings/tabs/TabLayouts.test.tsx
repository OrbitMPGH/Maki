import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { UNSAFE_createBrowserHistory, unstable_HistoryRouter as HistoryRouter } from 'react-router-dom'
import { afterAll, afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { page } from 'vitest/browser'
import {
  autoTagRules,
  backupSettings,
  backups,
  dumpProgressDownloading,
  dumpProgressIdle,
  hostDesktop,
  hostDocker,
  imageCache,
  libraryDefaults,
  monitoring,
  nameParsing,
  pageConversionOff,
  pageConversionRunning,
  recommendationIndex,
  recycleBin,
  rootFolderRules,
  rootFolders,
  securitySettings,
  updateSettings,
  updateStatusAvailable,
  updateStatusCurrent,
  upscalingOff,
  upscalingOn,
} from '../../../../.storybook/mocks/settings/data'
import { healthOptions } from '../../../../.storybook/mocks/operations/health'
import { announceSettingsTarget, forgetSettingsTarget, settingAnchor } from '../../../components/settings/settingsTarget'
import { i18n } from '../../../i18n'
import { mindModalEntries } from '../../../lib/useModalHistory'
import { settingsServer } from '../testServer'

vi.mock('../../../auth/AuthProvider', () => ({
  AuthProvider: () => null,
  useAuth: () => ({ me: { isAdmin: true }, can: () => true }),
}))
// The tests run on localhost, where nothing can be locked out.
vi.mock('../../../components/settings/pageAddress', () => ({ isLoopback: () => false, isPlainHttp: () => true }))

import { Layout as LibraryLayout } from './LibraryTabLayout'
import { Layout as SystemLayout } from './SystemTabLayout'

const startedAt = window.location.href
const history = UNSAFE_createBrowserHistory({ v5Compat: true })
mindModalEntries(history)

let host: HTMLElement
let root: Root
let server: ReturnType<typeof settingsServer>
/** The answers are held back: the bars are what is looked at. */
let held = false
/** Everything that was asked of the server besides reading. */
const asked: string[] = []

const settle = (ms = 80) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))

function serve(records: Record<string, object>) {
  server = settingsServer(records)
  const answer = globalThis.fetch
  vi.stubGlobal('fetch', (input: string, init: RequestInit = {}) => {
    const path = String(input).replace(/^.*\/api\/v1/, '')
    if (init.method && init.method !== 'GET' && path !== '/settings/naming/preview') asked.push(`${init.method} ${path}`)
    return answer(input, init)
  })
}

async function show(node: ReactNode) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () =>
    root.render(
      <MantineProvider env="test">
        <I18nProvider i18n={i18n}>
          <QueryClientProvider client={client}>
            <HistoryRouter history={history}>{node}</HistoryRouter>
          </QueryClientProvider>
        </I18nProvider>
      </MantineProvider>,
    ),
  )
  // The example of the file name waits for typing to end, and the first test for everything to load.
  await settle(500)
  for (let i = 0; i < 20 && !held && host.querySelector('.settings-summary-wait'); i++) await settle(100)
}

beforeEach(async () => {
  await page.viewport(1280, 900)
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  asked.length = 0
  held = false
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  history.push('/settings')
})
afterEach(async () => {
  forgetSettingsTarget()
  await act(async () => root.unmount())
  await settle()
  host.remove()
  vi.unstubAllGlobals()
})
afterAll(() => window.history.replaceState(null, '', startedAt))

const inSight = (el: Element) => el.closest('[hidden], [inert]') === null && el.getClientRects().length > 0
const row = (name: string) => {
  const found = [...host.querySelectorAll<HTMLElement>('.setting-row')].find(
    (r) => inSight(r) && r.querySelector('.setting-row-label')?.textContent?.startsWith(name),
  )
  if (!found) throw new Error(`No row "${name}"`)
  return found
}
/** What a row says beside its name. */
const says = (name: string) => row(name).querySelector('.setting-row-value')?.textContent ?? ''
const press = async (el: Element | null | undefined) => {
  if (!el) throw new Error('Nothing to press')
  await act(async () => (el as HTMLElement).click())
  await settle(250)
}
const openRow = (name: string) => press(row(name).querySelector('.setting-row-open'))
const button = (name: string, within: ParentNode = host) => [...within.querySelectorAll('button')].find((b) => b.textContent === name && inSight(b))
const dialog = () => document.querySelector<HTMLElement>('[role="dialog"]')
const target = async (id: string) => {
  await act(async () => announceSettingsTarget(id))
  await settle(250)
}

const naming = {
  seriesFolder: 'Lanterns Over Kasumi (2021)',
  chapterFile: 'Lanterns Over Kasumi - c012',
  seriesFolderErrors: [],
  chapterErrors: [],
  chapterTitleErrors: [],
}

const LIBRARY_OFF: Record<string, object> = {
  '/rootfolder': [],
  '/rootfolder/rules': [],
  '/dropfolder/settings': { enabled: false, path: null, intervalMinutes: 5, placement: 'copy' },
  '/dropfolder': { enabled: false, path: null, lastRunAt: null, lastError: null, pending: [] },
  '/settings/nameparsing': { ...nameParsing, languages: [] },
  '/settings/library': { ...libraryDefaults, incognitoByRating: {} },
  '/settings/naming/preview': naming,
  '/pageconversion': pageConversionOff,
  '/settings/creditscan': { enabled: false },
  '/settings/watermarks': { enabled: false, series: 0, files: 0, searched: 0, total: 0, working: null, idle: false },
  '/upscaling': upscalingOff,
  '/settings/monitoring': { ...monitoring, defaultMode: 'All' },
  '/tags/rules': [],
  '/settings/metadata': { dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false },
  '/settings/metadata/dump-progress': dumpProgressIdle,
  '/settings/recommendations': { ...recommendationIndex, embeddingModel: 'off' },
  '/recyclebin': { ...recycleBin, totalBytes: 0, entries: [] },
  '/series': [],
}
const LIBRARY_ON: Record<string, object> = {
  '/rootfolder': rootFolders,
  '/rootfolder/rules': rootFolderRules,
  '/dropfolder/settings': { enabled: true, path: '/drop', intervalMinutes: 5, placement: 'move' },
  '/dropfolder': { enabled: true, path: '/drop', lastRunAt: null, lastError: null, pending: [] },
  '/settings/nameparsing': nameParsing,
  '/settings/library': libraryDefaults,
  '/settings/naming/preview': naming,
  '/pageconversion': pageConversionRunning,
  '/settings/creditscan': { enabled: true },
  '/settings/watermarks': { enabled: true, series: 2, files: 12, searched: 402, total: 1739, working: null, idle: false },
  '/upscaling': upscalingOn,
  '/settings/monitoring': { defaultMode: 'Smart', unmonitorSpecials: true, skipChapterZero: true },
  '/tags/rules': autoTagRules,
  '/settings/metadata': { dumpPresent: true, dumpSizeBytes: 1024 ** 3, dumpRefreshedAt: null, dumpDownloadFailed: false },
  '/settings/metadata/dump-progress': dumpProgressDownloading,
  '/settings/recommendations': { ...recommendationIndex, embeddingModel: 'base', modelSwitching: false },
  '/recyclebin': recycleBin,
  '/series': [{ id: 1, title: 'Lanterns Over Kasumi', monitored: true }],
}
/** Rows whose value comes from a request. */
const LIBRARY_ROWS = [
  'Where new series go',
  'Drop folder',
  'File name parsing',
  'Naming',
  'Page conversion',
  'Credit pages',
  'Watermarks',
  'Server upscaling',
  'Monitoring',
  'Incognito',
  'Auto-tag rules',
  'Metadata database',
  'Semantic search',
  'Recycle bin',
]

const SYSTEM: Record<string, object> = {
  '/system/status': { version: '0.32.0', startTime: new Date(Date.now() - 3 * 24 * 60 * 60 * 1000 - 60_000).toISOString() },
  '/system/update': updateStatusCurrent,
  '/settings/updates': updateSettings,
  '/needs-you/summary': { count: 0, worst: null, health: 0, healthBlocked: false },
  '/system/host': hostDocker,
  '/settings/security': { ...securitySettings, requireHttps: false },
  '/system/backups': backups,
  '/settings/backup': backupSettings,
  '/system/image-cache': imageCache,
  '/health/options': healthOptions,
  '/rootfolder': rootFolders,
  '/logs/settings': {
    level: 'Information',
    httpRequests: 'Minimal',
    slowRequestMs: 1000,
    fileSizeMb: 20,
    retainedFiles: 7,
    accessLog: false,
    accessLogRunning: false,
    logDir: '/config/logs',
  },
}
const SYSTEM_ROWS = ['Updates', 'Backups', 'Schedule', 'What is written', 'Network', 'Image cache', 'Library health']

describe('what the rows of Library say', () => {
  it('is one word while a setting is off or empty', async () => {
    serve(LIBRARY_OFF)
    await show(<LibraryLayout />)
    expect(Object.fromEntries(LIBRARY_ROWS.map((name) => [name, says(name)]))).toEqual({
      'Where new series go': 'The first folder',
      'Drop folder': 'Off',
      'File name parsing': 'English',
      Naming: 'Lanterns Over Kasumi - c012',
      'Page conversion': 'Off',
      'Credit pages': 'Found when a chapter opens',
      Watermarks: 'Off',
      'Server upscaling': 'Off',
      Monitoring: 'All chapters',
      Incognito: 'Off',
      'Auto-tag rules': 'None',
      'Metadata database': 'Not downloaded yet',
      'Semantic search': 'Off',
      'Recycle bin': 'Empty',
    })
  })

  it('is what is set, and what runs now', async () => {
    serve(LIBRARY_ON)
    await show(<LibraryLayout />)
    expect(says('/library/manga')).toBe('842 GB free, 5 GB kept free')
    expect(says('Z:\\old-archive')).toBe("Can't be reached")
    expect(says('Where new series go')).toBe('By 1 rule')
    expect(says('Drop folder')).toBe('Every 5 minutes, moves')
    expect(says('File name parsing')).toMatch(/^English and Français/)
    expect(says('Page conversion')).toMatch(/, 1,530 files to go$/)
    expect(says('Credit pages')).toBe('Found in the background')
    expect(says('Watermarks')).toBe('On, 402 of 1,739 files searched')
    expect(says('Server upscaling')).toBe('Maki 2x and 2 more on CPU')
    expect(says('Monitoring')).toBe('Smart, specials and chapter 0 skipped')
    expect(says('Incognito')).toBe('Full for Pornographic, no scrobble for Erotica, off for the rest')
    expect(says('Auto-tag rules')).toBe('2 rules, 1 on')
    expect(says('Metadata database')).toMatch(/^Refreshing, \d+%$/)
    expect(says('Semantic search')).toBe('On, 168,204 series')
    expect(says('Recycle bin')).toMatch(/files?, 312 MB, kept 14 days$/)
  })

  it('is a bar until the settings are there', async () => {
    serve(LIBRARY_ON)
    server.hold()
    held = true
    await show(<LibraryLayout />)
    for (const name of LIBRARY_ROWS) {
      expect(row(name).querySelector('.settings-summary-wait'), name).not.toBeNull()
      expect(says(name), name).toBe('')
    }
    server.release()
    await settle(600)
    expect(says('Credit pages')).toBe('Found in the background')
  })

  it('says so when they could not be read, and the page has Retry', async () => {
    serve({})
    await show(<LibraryLayout />)
    for (const name of LIBRARY_ROWS) expect(says(name), name).toBe("Couldn't load")
    await openRow('Watermarks')
    expect(host.textContent).toContain("Couldn't load this section")
  })
})

describe('what the rows of System say', () => {
  it('is what is set', async () => {
    serve(SYSTEM)
    await show(<SystemLayout />)
    expect(host.textContent).toContain('Running for 3 days')
    expect(says('Updates')).toBe('Up to date')
    expect(says('Backups')).toMatch(/^3 kept, latest /)
    expect(says('Schedule')).toBe('On, keeps 7 of each kind')
    expect(says('What is written')).toBe('Information, 7 files of 20 MB')
    expect(says('Network')).toBe('Set by the container')
    expect(says('Image cache')).toMatch(/^[\d,]+ posters, /)
    expect(says('Library health')).not.toBe('')
  })

  it('is off, none and this computer', async () => {
    serve({
      ...SYSTEM,
      '/system/backups': [],
      '/settings/backup': { retention: 7, scheduled: false },
      '/system/host': hostDesktop,
      '/system/update': updateStatusAvailable,
      '/health/options': { ...healthOptions, automaticScanning: false },
    })
    await show(<SystemLayout />)
    expect(says('Updates')).toBe('0.33.0 is available')
    expect(says('Backups')).toBe('None yet')
    expect(says('Schedule')).toBe('Off')
    expect(says('Network')).toBe('This computer only')
    expect(says('Library health')).toBe('No daily scan, warns below 50 GiB')
  })

  it('is a bar until the settings are there', async () => {
    serve(SYSTEM)
    server.hold()
    held = true
    await show(<SystemLayout />)
    for (const name of SYSTEM_ROWS) expect(row(name).querySelector('.settings-summary-wait'), name).not.toBeNull()
    server.release()
    await settle(300)
    expect(says('Schedule')).toBe('On, keeps 7 of each kind')
  })

  it('says so when they could not be read', async () => {
    serve({})
    await show(<SystemLayout />)
    for (const name of SYSTEM_ROWS) expect(says(name), name).toBe("Couldn't load")
  })
})

describe('the free space of This server', () => {
  it('is that of the fullest folder that can be reached', async () => {
    serve({ ...SYSTEM, '/rootfolder': [{ ...rootFolders[0], freeSpace: 1024 ** 3, accessible: false }, rootFolders[1]] })
    await show(<SystemLayout />)
    const figure = [...host.querySelectorAll('.figure-strip-item')].find((f) => f.textContent?.includes('Free space'))
    expect(figure?.textContent).toContain('118 GB')
    expect(figure?.textContent).toContain('/library/webtoons')
  })
})

describe('a link to one setting', () => {
  const anchor = (id: string) => [...host.querySelectorAll(`[id="setting-${id}"]`)].filter(inSight)

  it('opens the page the setting is on', async () => {
    serve({ ...LIBRARY_ON, '/rootfolder': [rootFolders[0]] })
    await show(<LibraryLayout />)
    await target('skip-chapter-zero')
    expect(anchor('skip-chapter-zero')).toHaveLength(1)
    await target('low-disk-hold')
    expect(anchor('low-disk-hold')).toHaveLength(1)
  })

  it('stays at the folders when there is more than one to choose from', async () => {
    serve(LIBRARY_ON)
    await show(<LibraryLayout />)
    await target('low-disk-hold')
    expect(row('/library/manga')).toBeDefined()
    expect(row('/library/webtoons')).toBeDefined()
  })

  it('finds nothing for an address nobody wrote on purpose', () => {
    expect(settingAnchor('"')).toBeNull()
    expect(settingAnchor('a\\', '\n]')).toBeNull()
  })

  it('finds the backup check on the page of Library health', async () => {
    serve(SYSTEM)
    await show(<SystemLayout />)
    await target('backup-freshness')
    expect(row('Backup freshness')).toBeDefined()
  })
})

describe('what asks before it happens', () => {
  it('renaming every series', async () => {
    serve(LIBRARY_ON)
    await show(<LibraryLayout />)
    await openRow('Naming')
    await press(button('Rename every series to current format'))
    expect(dialog()?.textContent).toContain('Rename every series')
    expect(asked).toEqual([])
    await press(button('Rename all', dialog()!))
    expect(asked).toEqual(['POST /series/rename'])
  })

  it('removing a root folder', async () => {
    serve(LIBRARY_ON)
    await show(<LibraryLayout />)
    await openRow('/library/webtoons')
    await press(button('Remove folder'))
    expect(dialog()?.textContent).toContain('Remove this root folder?')
    expect(dialog()?.textContent).toContain('/library/webtoons')
    expect(asked).toEqual([])
    // Drawn in place in a test, so it is under the rows that are hidden behind the folder's page.
    await press([...dialog()!.querySelectorAll('button')].find((b) => b.textContent === 'Remove folder'))
    expect(asked).toEqual(['DELETE /rootfolder/2'])
  })

  it('requiring HTTPS from a plain HTTP address, also from the page head', async () => {
    serve(SYSTEM)
    await show(<SystemLayout />)
    await openRow('Network')
    await press(row('Require HTTPS').querySelector('input'))
    await press(button('Save'))
    expect(dialog()?.textContent).toContain('Require HTTPS from a plain HTTP address?')
    expect(asked).toEqual([])
    await press(button('Save anyway', dialog()!))
    expect(asked).toEqual(['PUT /settings/security'])
  })

  it('restoring a backup', async () => {
    serve(SYSTEM)
    await show(<SystemLayout />)
    await openRow('Backups')
    await press(button('Restore', dialog()!))
    const question = [...document.querySelectorAll<HTMLElement>('[role="dialog"]')].find((d) => d.textContent?.includes('Restore & restart'))
    expect(question?.textContent).toContain(backups[0].name)
    expect(asked).toEqual([])
  })

  it('restoring from a file', async () => {
    serve(SYSTEM)
    await show(<SystemLayout />)
    const input = document.querySelector<HTMLInputElement>('input[type="file"]')!
    const files = new DataTransfer()
    files.items.add(new File(['x'], 'from-another-server.zip'))
    input.files = files.files
    await act(async () => {
      input.dispatchEvent(new Event('change', { bubbles: true }))
    })
    expect(dialog()?.textContent).toContain('Restore from-another-server.zip?')
    expect(dialog()?.textContent).toContain('Restore & restart')
    expect(asked).toEqual([])
  })
})
