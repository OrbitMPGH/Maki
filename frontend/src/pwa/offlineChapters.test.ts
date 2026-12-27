import { afterEach, expect, it, vi } from 'vitest'
import { cacheMatch, cachePut, deleteCache } from '../lib/pwa/cache'
import { cacheNames, type OfflineChapter } from './contract'
import { deleteUserRecords, getOfflineChapter, putOfflineChapter } from './db'
import { browsingCopiesBytes, clearBrowsingCopies, holdChaptersOffline, loadOfflineChapters } from './offlineChapters'

vi.mock('./db', { spy: true })

const USER = 987_001
const all = [cacheNames.data(USER), cacheNames.covers(USER), cacheNames.chapters(USER)]

afterEach(async () => {
  await loadOfflineChapters(null)
  await deleteUserRecords(USER)
  await Promise.all(all.map(deleteCache))
})

it('measures and clears the browsing copies without touching saved chapters', async () => {
  for (const name of all) await cachePut(name, '/copy', new Response('12345'))

  expect(await browsingCopiesBytes(USER)).toBe(10)
  await clearBrowsingCopies(USER)

  expect(await browsingCopiesBytes(USER)).toBe(0)
  expect(await cacheMatch(cacheNames.chapters(USER), '/copy')).toBeDefined()
})

const saved: OfflineChapter = {
  userId: USER,
  chapterId: 7,
  seriesId: 3,
  pageVersion: 'v1',
  pageCount: 2,
  bytes: 10,
  savedAt: '2026-12-01T00:00:00Z',
  reason: 'auto',
  state: 'saved',
}

it('keeps a removal on hold when its undo cannot read the record, for another try or for good', async () => {
  await putOfflineChapter(saved)
  await loadOfflineChapters(USER)
  const first = holdChaptersOffline([7])!
  vi.mocked(getOfflineChapter).mockRejectedValueOnce(new Error('No storage'))
  await expect(first.undo()).rejects.toThrow('No storage')
  // Still held, so it cannot be held a second time.
  expect(holdChaptersOffline([7])).toBeNull()
  await first.undo()

  const second = holdChaptersOffline([7])!
  expect(await getOfflineChapter(USER, 7)).toMatchObject({ reason: 'auto' })
  vi.mocked(getOfflineChapter).mockRejectedValueOnce(new Error('No storage'))
  await expect(second.undo()).rejects.toThrow('No storage')
  await second.commit()
  expect(await getOfflineChapter(USER, 7)).toBeUndefined()
})
