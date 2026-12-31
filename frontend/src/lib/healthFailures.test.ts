import { expect, it } from 'vitest'
import { byReason } from './healthFailures'

const failed = (id: number, message: string) => ({ id, relativePath: `Series/${id}.cbz`, message })

it('says every reason once, the most common first, with its files in order', () => {
  const groups = byReason([failed(1, 'Not listed'), failed(2, 'No source'), failed(3, 'No source'), failed(4, 'Not listed'), failed(5, 'No source')])
  expect(groups.map(({ message, files }) => [message, files.map((file) => file.id)])).toEqual([
    ['No source', [2, 3, 5]],
    ['Not listed', [1, 4]],
  ])
  expect(byReason([])).toEqual([])
})
