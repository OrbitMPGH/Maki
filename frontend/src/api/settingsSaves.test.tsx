import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider, type QueryKey } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'

vi.mock('../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))

import { useSaveHealthOptions } from './health'
import { useSaveBackupSettings, useSaveLibrarySettings, useSaveMonitoringSettings } from './hooks'
import { useSaveUpscaling } from './upscaling'

afterEach(() => vi.unstubAllGlobals())

type Json = Record<string, unknown>
interface Case {
  useSave: () => { mutateAsync: (patch: never) => Promise<unknown> }
  key: QueryKey
  /** Where the PUT goes and what the server holds before it. */
  path: string
  record: Json
  /** Where the record is read, and the answer around it, when that is not the PUT's address. */
  readPath?: string
  wrap?: (record: Json) => Json
  patches: [Json, Json]
  /** The record after both. */
  both: Json
  /** What the two requests carry. */
  bodies: [Json, Json]
}

const library = {
  writeComicInfo: false,
  folderNamingMode: 'keep-original',
  incognitoByRating: { safe: 'Off', erotica: 'Full' },
  chapterFormat: '{Chapter:000}',
}
const rules = { safe: 'ScrobbleOnly', erotica: 'Full' }
const upscaling = { enabled: true, models: ['span-s'], threads: 3, jpegXl: false, prepare: { enabled: false, days: 30, mb: 2048 } }
const health = { warningPercent: 12, scanHour: 5, automaticScanning: true }

const cases: Record<string, Case> = {
  library: {
    useSave: () => useSaveLibrarySettings(),
    key: ['settings', 'library'],
    path: '/settings/library',
    record: library,
    patches: [{ incognitoByRating: { safe: 'ScrobbleOnly' } }, { incognitoByRating: { erotica: 'Off' } }],
    both: { ...library, incognitoByRating: { safe: 'ScrobbleOnly', erotica: 'Off' } },
    bodies: [
      { ...library, incognitoByRating: rules },
      { ...library, incognitoByRating: { ...rules, erotica: 'Off' } },
    ],
  },
  upscaling: {
    useSave: () => useSaveUpscaling({ optimistic: true }),
    key: ['upscaling'],
    path: '/upscaling/settings',
    readPath: '/upscaling',
    wrap: (settings) => ({ settings, catalog: [] }),
    record: upscaling,
    patches: [{ jpegXl: true }, { prepare: { enabled: true } }],
    both: { ...upscaling, jpegXl: true, prepare: { ...upscaling.prepare, enabled: true } },
    bodies: [
      { ...upscaling, jpegXl: true },
      { ...upscaling, jpegXl: true, prepare: { ...upscaling.prepare, enabled: true } },
    ],
  },
  backup: {
    useSave: () => useSaveBackupSettings({ optimistic: true }),
    key: ['settings', 'backup'],
    path: '/settings/backup',
    record: { retention: 9, scheduled: false },
    patches: [{ scheduled: true }, { retention: 12 }],
    both: { retention: 12, scheduled: true },
    bodies: [
      { retention: 9, scheduled: true },
      { retention: 12, scheduled: true },
    ],
  },
  'health options': {
    useSave: () => useSaveHealthOptions({ optimistic: true }),
    key: ['health-workspace', '/options'],
    path: '/health/options',
    record: health,
    patches: [{ automaticScanning: false }, { scanHour: 2 }],
    both: { ...health, automaticScanning: false, scanHour: 2 },
    bodies: [
      { ...health, automaticScanning: false },
      { ...health, automaticScanning: false, scanHour: 2 },
    ],
  },
  // The one endpoint that takes a patch, so only the change is sent.
  monitoring: {
    useSave: () => useSaveMonitoringSettings(),
    key: ['settings', 'monitoring'],
    path: '/settings/monitoring',
    record: { defaultMode: 'MainOnly', unmonitorSpecials: false, skipChapterZero: false },
    patches: [{ unmonitorSpecials: true }, { skipChapterZero: true }],
    both: { defaultMode: 'MainOnly', unmonitorSpecials: true, skipChapterZero: true },
    bodies: [{ unmonitorSpecials: true }, { skipChapterZero: true }],
  },
}

it.each(Object.entries(cases))('keeps both of two changes to the %s settings when the first is answered late', async (_name, c) => {
  let stored = c.record
  const bodies: unknown[] = []
  const wrap = c.wrap ?? ((record) => record)
  let answerFirst!: () => void
  const late = new Promise<void>((resolve) => {
    answerFirst = resolve
  })
  const json = (body: unknown) =>
    new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method !== 'PUT') return json(url.endsWith(c.readPath ?? c.path) ? wrap(stored) : {})
      const body = JSON.parse(String(init.body)) as Json
      bodies.push(body)
      if (bodies.length === 1) await late
      stored = { ...stored, ...body }
      return json(wrap(stored))
    }),
  )

  const client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  client.setQueryData(c.key, wrap(c.record))
  let save!: (patch: never) => Promise<unknown>
  function Probe() {
    save = c.useSave().mutateAsync
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>))

  await act(async () => {
    const first = save(c.patches[0] as never)
    const second = save(c.patches[1] as never)
    await vi.waitFor(() => expect(bodies).toHaveLength(1))
    // Both show while the first is still on its way.
    expect(client.getQueryData(c.key)).toEqual(wrap(c.both))
    answerFirst()
    await Promise.all([first, second])
  })

  expect(bodies).toEqual(c.bodies)
  expect(stored).toEqual(c.both)
  expect(client.getQueryData(c.key)).toEqual(wrap(c.both))
  await act(async () => root.unmount())
})
