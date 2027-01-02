import { QueryClient } from '@tanstack/react-query'
import { beforeEach, expect, it } from 'vitest'
import { NEEDS_YOU_KEY } from './needsYou'
import { createNeedsYouWatch } from './needsYouWatch'

let client: QueryClient
let mayChange: (id: number, status: string, errorKey?: string | null) => boolean

beforeEach(() => {
  client = new QueryClient()
  const watch = createNeedsYouWatch(client)
  mayChange = (id, status, errorKey = null) => watch({ id, status, errorKey })
})

it('leaves the list alone through every step of a healthy download', () => {
  client.setQueryData([...NEEDS_YOU_KEY, 'summary'], { count: 0, worst: null, health: 0 })
  const steps = ['Queued', 'FetchingPages', 'Downloading', 'Validating', 'Packaging', 'Importing', 'Completed']
  expect(steps.filter((step) => mayChange(1, step))).toEqual([])
})

it('asks again when an item gets a problem and once when it leaves it', () => {
  expect(mayChange(1, 'Failed')).toBe(true)
  expect(mayChange(1, 'Queued')).toBe(true)
  expect(mayChange(1, 'Validating')).toBe(false)
  expect(mayChange(1, 'RateLimited')).toBe(true)
  expect(mayChange(1, 'Downloading')).toBe(true)
  expect(mayChange(1, 'Downloading')).toBe(false)
  expect(mayChange(2, 'AwaitingImport')).toBe(true)
  expect(mayChange(2, 'Completed')).toBe(true)
  expect(mayChange(3, 'Queued', 'error.download.diskFull')).toBe(true)
})

it('counts any change but progress while something waits already', () => {
  client.setQueryData([...NEEDS_YOU_KEY, 'summary'], { count: 3, worst: null, health: 2 })
  expect(mayChange(1, 'Completed')).toBe(true)
  expect(mayChange(1, 'Downloading')).toBe(false)

  // What the health page lists is not settled by a download.
  client.setQueryData([...NEEDS_YOU_KEY, 'summary'], { count: 2, worst: null, health: 2 })
  expect(mayChange(1, 'Completed')).toBe(false)
  client.setQueryData([...NEEDS_YOU_KEY, 'list', 'activity'], [{ id: 'download-failed:x', area: 'activity' }])
  expect(mayChange(1, 'Completed')).toBe(true)
})
