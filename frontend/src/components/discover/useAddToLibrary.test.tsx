import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const person = vi.hoisted(() => ({ mayAdd: true }))
vi.mock('../../auth/AuthProvider', () => ({ useAuth: () => ({ can: () => person.mayAdd }) }))
const { show, own } = vi.hoisted(() => ({ show: vi.fn(), own: vi.fn(() => 'toast') }))
vi.mock('../../lib/toast', () => ({ notifications: { show, own, hide: () => {} }, actionTime: () => 30_000, useHeldClock: () => ({}) }))
vi.mock('../../api/signalr', () => ({ useHubConnected: () => true, stopConnection: () => {}, onHubEvent: () => () => {}, onHubUp: () => () => {}, quietInboxToast: () => {} }))

import type { MangaBakaDetail, RecommendationItem } from '../../api/hooks'
import type { RootFolder } from '../../api/types'
import { followedAdds } from './followAdds'
import { useAddToLibrary, type AddOutcome, type AddToLibrary } from './useAddToLibrary'

const item = (id: string) => ({ providerId: id, title: `Title ${id}`, thumbUrl: null, coverUrl: null }) as RecommendationItem
const detail = (rating: string | null, animeResume: unknown = null) =>
  ({ title: 'The whole title', contentRating: rating, animeResume }) as unknown as MangaBakaDetail
const rootFolders = [{ id: 1, path: '/manga' }, { id: 2, path: '/manhwa' }, { id: 3, path: '/other' }] as RootFolder[]

const asked: string[] = []
const posted: Record<string, unknown>[] = []
/** Held back until the test lets it go. */
let route: Promise<unknown>
let answer: () => Promise<Response> | Response
let root: Root
let client: QueryClient
let flow: AddToLibrary
interface Shown {
  item: RecommendationItem | null
  detail?: MangaBakaDetail
  inLibrarySeriesId?: number | null
}

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const added = (warnings: string[] = []) => json({ id: 70, warnings })

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  person.mayAdd = true
  asked.length = 0
  posted.length = 0
  show.mockClear()
  own.mockClear()
  followedAdds.clear()
  route = Promise.resolve({ rootFolderId: null, ruleId: null })
  answer = () => added()
  client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  root = createRoot(document.createElement('div'))
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const path = String(input instanceof Request ? input.url : input).replace(/^.*\/api\/v1/, '')
      if (path.includes('initialize.json')) return json({ apiRoot: '/api/v1' })
      asked.push(`${init?.method ?? 'GET'} ${path.split('?')[0]}`)
      if (path.startsWith('/rootfolder/route')) return json(await route)
      if (path === '/settings/library') return json({ incognitoByRating: { erotica: 'Full' }, newSeriesMonitorMode: 'Future' })
      if (path === '/series' && init?.method === 'POST') {
        posted.push(JSON.parse(String(init.body)))
        return answer()
      }
      return json([])
    }),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  vi.unstubAllGlobals()
})

function Window({ item: shown, detail: known, inLibrarySeriesId = null }: Shown) {
  flow = useAddToLibrary(shown, known, { inLibrarySeriesId, rootFolders, addedFrom: 'recommendation' })
  return null
}
/** A window that shows this, with every answer in. */
async function open(shown: Shown) {
  await act(async () => root.render(<QueryClientProvider client={client}><Window {...shown} /></QueryClientProvider>))
  await settle()
}
const settle = () => act(async () => void (await new Promise((done) => setTimeout(done, 20))))
async function add(): Promise<AddOutcome> {
  let outcome: AddOutcome
  await act(async () => {
    outcome = await flow.add()
  })
  return outcome!
}

it('takes the folder of a rule that answers late, unless one was chosen', async () => {
  let arrive = (_: unknown) => {}
  route = new Promise((done) => (arrive = done))
  await open({ item: item('5') })
  expect(flow.rootFolderId).toBe('1')
  await act(async () => arrive({ rootFolderId: 2, ruleId: 1 }))
  await settle()
  expect(flow.rootFolderId).toBe('2')

  route = new Promise((done) => (arrive = done))
  await open({ item: item('6') })
  await act(async () => flow.setRootFolderId('3'))
  await act(async () => arrive({ rootFolderId: 2, ruleId: 1 }))
  await settle()
  expect(flow.rootFolderId).toBe('3')
  await add()
  expect(posted[0]).toMatchObject({ metadataProviderId: '6', rootFolderId: 3, addedFrom: 'recommendation' })
})

it('takes the incognito mode of the content rating once the detail is in, unless one was chosen', async () => {
  await open({ item: item('5') })
  expect(flow).toMatchObject({ incognito: 'Off', incognitoByRule: false })
  await open({ item: item('5'), detail: detail('erotica') })
  expect(flow).toMatchObject({ incognito: 'Full', incognitoByRule: true })

  await open({ item: item('6') })
  await act(async () => flow.setIncognito('ScrobbleOnly'))
  await open({ item: item('6'), detail: detail('erotica') })
  expect(flow).toMatchObject({ incognito: 'ScrobbleOnly', incognitoByRule: false })
})

it('sends no monitor mode that was not chosen, and starts over with the next title', async () => {
  await open({ item: item('5') })
  expect(flow.monitorMode).toBe('Future')
  await add()
  expect(posted[0]).not.toHaveProperty('monitorNewItems')
  // The rating isn't known here yet, and an "Off" would beat the rule the server has for it.
  expect(posted[0]).not.toHaveProperty('incognito')
  expect(posted[0]).toMatchObject({ monitored: true, upgradeProfileId: null })
  expect(flow).toMatchObject({ addedSeriesId: 70, seriesId: 70, adding: false })
  expect(await add()).toBe('skipped')

  await open({ item: item('6') })
  expect(flow).toMatchObject({ addedSeriesId: null, seriesId: null })
  await act(async () => flow.setMonitorMode('None'))
  await add()
  expect(posted[1]).toMatchObject({ metadataProviderId: '6', monitored: false, monitorNewItems: 'None' })
})

it('keeps its id for a retry, and takes a new one after a 410', async () => {
  await open({ item: item('5') })
  answer = () => json({ error: 'Busy' }, 503)
  expect(await add()).toBe('failed')
  answer = () => json({ error: 'Gone' }, 410)
  expect(await add()).toBe('failed')
  answer = () => added()
  expect(await add()).toBe('added')
  const ids = posted.map((body) => body.clientMutationId)
  expect(ids[1]).toBe(ids[0])
  expect(ids[2]).not.toBe(ids[0])
  expect(followedAdds.shown()).toHaveLength(1)
  expect(show).not.toHaveBeenCalled()
})

it('points at the archived copy an add ran into', async () => {
  await open({ item: item('5') })
  answer = () => json({ code: 'error.series.archivedExists', error: 'Archived', seriesId: 9 }, 409)
  expect(await add()).toBe('archived')
  expect(flow).toMatchObject({ archivedSeriesId: 9, seriesId: 9, addedSeriesId: null, adding: false })
  expect(own).not.toHaveBeenCalled()
  expect(followedAdds.marks().size).toBe(0)
})

it('says once that it was added, with the warnings when there are any', async () => {
  await open({ item: item('5'), detail: detail(null) })
  answer = () => added(['No folder.', 'No cover.'])
  await add()
  expect(show).toHaveBeenCalledExactlyOnceWith(
    expect.objectContaining({ title: 'Added The whole title', message: 'No folder. No cover.', autoClose: false }),
  )
})

it('can add again what Undo took back, as a new series', async () => {
  await open({ item: item('5') })
  await add()
  // The list still names it until it has refetched.
  await open({ item: item('5'), inLibrarySeriesId: 70 })
  await act(async () => followedAdds.forget(70))
  expect(flow).toMatchObject({ addedSeriesId: null, seriesId: null })
  answer = () => json({ error: 'Busy' }, 503)
  expect(await add()).toBe('failed')
  answer = () => json({ id: 71 })
  expect(await add()).toBe('added')
  expect(flow.seriesId).toBe(71)
  const ids = posted.map((body) => body.clientMutationId)
  expect(ids[1]).not.toBe(ids[0])
  expect(ids[2]).toBe(ids[1])
})

it('still answers when the window has moved on or closed', async () => {
  for (const next of [item('6'), null]) {
    followedAdds.clear()
    asked.length = 0
    await open({ item: item('5'), detail: detail(null, { coveredTo: 22 }) })
    let arrive = (_: Response) => {}
    answer = () => new Promise((done) => (arrive = done))
    let outcome: Promise<AddOutcome>
    await act(async () => {
      outcome = flow.add()
    })
    expect(flow.adding).toBe(true)
    await open({ item: next })
    expect(flow.adding).toBe(false)
    await act(async () => arrive(added()))
    expect(await outcome!).toBe('added')
    await settle()
    expect(followedAdds.get(70)).toMatchObject({ title: 'The whole title', step: 'added' })
    expect(asked).toContain('POST /series/70/anime-resume/apply')
    expect(flow.addedSeriesId).toBeNull()
  }
})

it('asks for nothing while closed, and for a folder only for what can be added', async () => {
  await open({ item: null })
  expect(asked).toEqual([])
  await open({ item: item('5'), inLibrarySeriesId: 3 })
  expect(asked).toEqual(['GET /settings/library', 'GET /upgrade-profiles'])
  expect(flow.seriesId).toBe(3)
  person.mayAdd = false
  await open({ item: item('6') })
  expect(asked).toHaveLength(2)
  person.mayAdd = true
  await open({ item: item('7') })
  expect(asked[2]).toBe('GET /rootfolder/route')
})
