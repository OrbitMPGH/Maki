import { describe, expect, it } from 'vitest'
import type { FileGroup, FileRun, SeriesMapFile } from '../api/health'
import { FOLD_ABOVE, isUniform, mapItems, STRIP_MAX, stretches, stripMarks, stripPaths } from './healthMap'

const run = (group: FileGroup, count: number, first?: string, last = first): FileRun => ({ group, count, first, last })
const file = (id: number, group: FileGroup = 'fine') => ({ id, group }) as SeriesMapFile

describe('the strip', () => {
  it('has one mark per file, in order', () => {
    expect(stripMarks([run('fine', 2), run('damaged', 1, '3'), run('unlinked', 1, '4'), run('duplicate', 1, '5')])).toEqual([
      'fine', 'fine', 'damaged', 'other', 'twice',
    ])
  })

  it('shares marks above the limit, and a shared one takes its worst state', () => {
    const marks = stripMarks([run('fine', 700), run('sizeMismatch', 1, '701'), run('missing', 1, '702'), run('fine', 798)])
    expect(marks).toHaveLength(STRIP_MAX)
    expect(marks.filter((mark) => mark !== 'fine')).toEqual(['missing'])
    expect(marks[70]).toBe('missing')
  })

  it('draws every state as one shape, trouble taller than fine files', () => {
    const { width, paths } = stripPaths(['fine', 'missing', 'fine'])
    expect(width).toBe(17)
    expect(paths).toEqual([
      ['fine', 'M0 4h5v12h-5zM12 4h5v12h-5z'],
      ['missing', 'M6 0h5v20h-5z'],
    ])
  })

  it('is not needed when all files share one state', () => {
    expect(isUniform([run('missing', 24, '1', '24')])).toBe(true)
    // Neighbours can come in more than one run of the same state.
    expect(isUniform([run('missing', 2, '1', '2'), run('missing', 1)])).toBe(true)
    expect(isUniform([run('missing', 23, '1', '23'), run('fine', 1)])).toBe(false)
    expect(isUniform([run('missing', 1, '1'), run('damaged', 1, '2')])).toBe(false)
  })

  it('says where files stand only when they stand together', () => {
    expect(
      stretches([run('fine', 40), run('missing', 8, '41', '48'), run('damaged', 1, '55'), run('fine', 3), run('damaged', 2, '59', '60')]),
    ).toEqual([
      { group: 'missing', count: 8, first: '41', last: '48' },
      { group: 'damaged', count: 3 },
    ])
  })
})

describe('the map', () => {
  it('shows every file up to the limit', () => {
    const files = Array.from({ length: FOLD_ABOVE }, (_, i) => file(i))
    expect(mapItems(files, new Set())).toHaveLength(FOLD_ABOVE)
  })

  it('folds fine files that stand together above it, until they are opened', () => {
    const files = Array.from({ length: 400 }, (_, i) => file(i, i === 40 ? 'missing' : i === 42 ? 'damaged' : 'fine'))
    const items = mapItems(files, new Set())
    expect(items.map((item) => ('fold' in item ? item.fold.length : item.file.id))).toEqual([40, 40, 41, 42, 357])
    expect(mapItems(files, new Set([0]))).toHaveLength(44)
  })
})
