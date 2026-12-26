import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))
const server = vi.hoisted(() => ({
  stored: {} as object,
  sent: [] as object[],
  /** What happens to each PUT in turn. The rest are stored right away. */
  answers: [] as ('late' | 'refused')[],
  release: () => {},
  /** The fields the server adds to what it was sent. */
  readOnly: {} as object,
}))
vi.mock('./client', async (original) => ({
  ...(await original<typeof import('./client')>()),
  api: async (_path: string, options: RequestInit = {}) => {
    if (options.method !== 'PUT') return structuredClone(server.stored)
    const body = JSON.parse(options.body as string) as object
    server.sent.push(body)
    const answer = server.answers.shift()
    if (answer === 'late') await new Promise<void>((resolve) => (server.release = resolve))
    if (answer === 'refused') throw new Error('refused')
    server.stored = { ...body, ...server.readOnly }
    return structuredClone(server.stored)
  },
}))

import {
  useSaveDownloadSettings,
  useSaveImportListSettings,
  useSaveOpdsSettings,
  useSaveProgressSettings,
  useSaveRatingPromptsSettings,
  useSaveReadFileCleanupSettings,
  useSaveReadingStatusSettings,
  useSaveScrobbleSettings,
  useSaveSourceLanguages,
  useSaveUiSettings,
} from './hooks'
import { useSaveRatingSettings } from './ratings'
import { useSaveReaderSettings } from './reader'
import { useSaveUpgradeSettings } from './upgrades'

interface Record {
  name: string
  useSave: () => { mutateAsync: (patch: never) => Promise<unknown> }
  key: string[]
  /** Away from every default the server falls back to, so a dropped field shows. */
  stored: object
  first: object
  second: object
  /** Both changes on the record, where a shallow spread is not how they land. */
  both?: object
  afterFirst?: object
  readOnly?: object
}

const records: Record[] = [
  {
    name: 'ui',
    useSave: useSaveUiSettings,
    key: ['settings', 'ui'],
    stored: {
      startPage: 'discover',
      homeLayout: { enabled: true, sections: [{ id: 'continue', visible: false }] },
      seriesSections: { related: false, similar: true },
      titleLanguage: 'ja',
      language: 'sv',
      cardProgress: 'reading',
    },
    first: { seriesSections: { related: true } },
    second: { seriesSections: { similar: false } },
    both: { seriesSections: { related: true, similar: false } },
    afterFirst: { seriesSections: { related: true, similar: true } },
  },
  {
    name: 'reader and Kavita',
    useSave: useSaveReaderSettings,
    key: ['settings', 'reader'],
    stored: { defaults: { mode: 'webtoon', gap: 12 }, pushToKavita: true, pullFromKavita: true },
    first: { pushToKavita: false },
    second: { pullFromKavita: false },
  },
  {
    name: 'progress',
    useSave: useSaveProgressSettings,
    key: ['progress', 'settings'],
    stored: { enabled: true, streaks: false, compare: true, timeZone: 'Asia/Tokyo' },
    first: { streaks: true },
    second: { compare: false },
  },
  {
    name: 'rating prompts',
    useSave: useSaveRatingPromptsSettings,
    key: ['settings', 'rating-prompts'],
    stored: { enabled: true, eachVolume: true },
    first: { enabled: false },
    second: { eachVolume: false },
  },
  {
    name: 'ratings',
    useSave: useSaveRatingSettings,
    key: ['settings', 'ratings'],
    stored: { precision: 'tenth', categories: [{ key: 'story', enabled: true }] },
    first: { precision: 'half' },
    second: { categories: [{ key: 'story', enabled: false }] },
  },
  {
    name: 'reading status',
    useSave: () => useSaveReadingStatusSettings({ atOnce: true }),
    key: ['settings', 'reading-status'],
    stored: { autoHoldDays: 45, autoDropDays: 120 },
    first: { autoHoldDays: null },
    second: { autoDropDays: null },
  },
  {
    name: 'OPDS',
    useSave: useSaveOpdsSettings,
    key: ['settings', 'opds'],
    stored: { enabled: true, trackProgress: true, komga: true },
    first: { trackProgress: false },
    second: { komga: false },
    readOnly: { hasToken: true, tokenPrefix: 'ab12', feedUrl: null },
  },
  {
    name: 'download',
    useSave: () => useSaveDownloadSettings({ atOnce: true }),
    key: ['settings', 'download'],
    stored: { concurrentChapters: 3, retryEnabled: true, retryMaxAttempts: 7, useHardlinks: false, sourceOrder: 'quality' },
    first: { retryEnabled: false },
    second: { useHardlinks: true },
  },
  {
    name: 'read file cleanup',
    useSave: () => useSaveReadFileCleanupSettings({ atOnce: true }),
    key: ['settings', 'readcleanup'],
    stored: { enabled: true, days: 21, keepLast: false },
    first: { keepLast: true },
    second: { days: 30 },
  },
  {
    name: 'source languages',
    useSave: () => useSaveSourceLanguages({ atOnce: true }),
    key: ['settings', 'sources', 'languages'],
    stored: { order: ['en', 'ja'], disabled: ['ja'], available: ['en', 'ja'] },
    first: { order: ['ja', 'en'] },
    second: { disabled: [] },
  },
  {
    name: 'upgrades',
    useSave: () => useSaveUpgradeSettings({ atOnce: true }),
    key: ['settings', 'upgrades'],
    stored: { enabled: true, defaultProfileId: 2, scanHour: 6, volumeSearch: true, unreadOnly: true },
    first: { volumeSearch: false },
    second: { defaultProfileId: null },
  },
  {
    name: 'trackers',
    useSave: () => useSaveScrobbleSettings({ atOnce: true }),
    key: ['settings', 'scrobble'],
    stored: { aniListClientId: '48211', intervalMinutes: 45, planToRead: true, libraryIds: '1,4' },
    first: { planToRead: false },
    second: { libraryIds: '1' },
  },
  {
    name: 'import lists',
    useSave: () => useSaveImportListSettings({ atOnce: true }),
    key: ['settings', 'importlists'],
    stored: { enabled: false, intervalMinutes: 90 },
    first: { enabled: true },
    second: { intervalMinutes: 120 },
  },
]

let root: Root
let client: QueryClient

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  root = createRoot(document.createElement('div'))
  server.sent = []
  server.answers = []
})
afterEach(() => act(async () => root.unmount()))

/** Two controls of one record, each with a save of its own, as two cards or a row and a form have. */
async function mount({ useSave, key, stored, readOnly = {} }: Record) {
  server.stored = { ...stored, ...readOnly }
  server.readOnly = readOnly
  client.setQueryData(key, structuredClone(server.stored))
  const saves: ((patch: object) => Promise<unknown>)[] = []
  function Control({ at }: { at: number }) {
    const { mutateAsync } = useSave()
    saves[at] = (patch) => mutateAsync(patch as never)
    return null
  }
  await act(async () =>
    root.render(
      <QueryClientProvider client={client}>
        <Control at={0} />
        <Control at={1} />
      </QueryClientProvider>,
    ),
  )
  return saves
}

const settle = () => act(async () => new Promise((resolve) => setTimeout(resolve, 5)))

describe.each(records)('saving $name', (record) => {
  const { key, stored, first, second } = record
  const afterFirst = { ...stored, ...(record.afterFirst ?? first) }
  const both = { ...stored, ...(record.both ?? { ...first, ...second }) }

  it('keeps two changes made at once, with the first answered late', async () => {
    const [one, two] = await mount(record)
    server.answers = ['late']
    const saves = [one(first), two(second)]
    await settle()
    expect(client.getQueryData(key)).toMatchObject(both)
    expect(server.sent).toEqual([afterFirst])
    await act(async () => {
      server.release()
      await Promise.all(saves)
    })
    expect(server.sent).toEqual([afterFirst, both])
    expect(client.getQueryData(key)).toMatchObject(both)
  })

  it('takes back only the change that was refused', async () => {
    const [one, two] = await mount(record)
    server.answers = ['late', 'refused']
    const saves = [one(first), two(second)]
    await settle()
    await act(async () => {
      server.release()
      await Promise.allSettled(saves)
    })
    await expect(saves[1]).rejects.toThrow('refused')
    expect(server.stored).toMatchObject(afterFirst)
    expect(client.getQueryData(key)).toMatchObject(afterFirst)
  })

  it('keeps a change made in another tab in between', async () => {
    const [one] = await mount(record)
    server.stored = { ...both, ...record.readOnly }
    await act(async () => void (await one(first)))
    expect(server.sent).toEqual([both])
  })
})
