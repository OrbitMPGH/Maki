import { expect, it } from 'vitest'
import { volumeWaits } from './volumeWaits'

const all = { indexer: true, client: true, scan: true, volumeSearch: true }

it.each([
  [true, true, true, []],
  [true, true, false, ['scan']],
  [true, false, true, ['client']],
  [true, false, false, ['client', 'scan']],
  [false, true, true, ['indexer']],
  [false, true, false, ['indexer', 'scan']],
  [false, false, true, ['indexer', 'client']],
  [false, false, false, ['indexer', 'client', 'scan']],
])('indexer %s, client %s, scan %s waits for %j', (indexer, client, scan, waits) => {
  expect(volumeWaits({ indexer, client, scan, volumeSearch: true })).toEqual(waits)
  // Only the search for volumes runs with the scan.
  expect(volumeWaits({ indexer, client, scan, volumeSearch: false })).toEqual(waits.filter((wait) => wait !== 'scan'))
})

it.each(['indexer', 'client', 'scan', 'volumeSearch'] as const)('says nothing before %s has loaded', (fact) => {
  expect(volumeWaits({ ...all, indexer: false, [fact]: undefined })).toBeUndefined()
})
