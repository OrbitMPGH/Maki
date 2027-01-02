import { expect, it } from 'vitest'
import type { ImportListSkipDto, ImportListSkipReason } from '../api/types'
import { entriesWaiting } from './importLists'

const skip = (id: number, reason: ImportListSkipReason): ImportListSkipDto => ({
  id,
  service: 'anilist',
  remoteId: String(id),
  title: `Series ${id}`,
  reason,
  createdAt: '2026-12-31T00:00:00Z',
})

it('counts only the entries no series was found for', () => {
  expect(entriesWaiting(undefined)).toBe(0)
  expect(entriesWaiting({ skipped: [] })).toBe(0)
  expect(
    entriesWaiting({
      skipped: [skip(1, 'Unmatched'), skip(2, 'Ignored'), skip(3, 'Removed'), skip(4, 'Unmatched'), skip(5, 'Added'), skip(6, 'Shortlisted')],
    }),
  ).toBe(2)
})
