import { afterEach, expect, it } from 'vitest'
import { cacheMatch, cachePut, deleteCache } from '../lib/pwa/cache'
import { cacheNames } from './contract'
import { browsingCopiesBytes, clearBrowsingCopies } from './offlineChapters'

const USER = 987_001
const all = [cacheNames.data(USER), cacheNames.covers(USER), cacheNames.chapters(USER)]

afterEach(() => Promise.all(all.map(deleteCache)))

it('measures and clears the browsing copies without touching saved chapters', async () => {
  for (const name of all) await cachePut(name, '/copy', new Response('12345'))

  expect(await browsingCopiesBytes(USER)).toBe(10)
  await clearBrowsingCopies(USER)

  expect(await browsingCopiesBytes(USER)).toBe(0)
  expect(await cacheMatch(cacheNames.chapters(USER), '/copy')).toBeDefined()
})
