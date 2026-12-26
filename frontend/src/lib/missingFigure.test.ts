import { describe, expect, it } from 'vitest'
import { pressMissing, type MissingFigure } from './missingFigure'

const start: MissingFigure = { completeness: 'all', sort: 'title', dir: 'desc', before: null }

describe('pressMissing', () => {
  it('filters and sorts by most missing', () => {
    expect(pressMissing(start)).toEqual({
      completeness: 'behind',
      sort: 'incomplete',
      dir: '',
      before: { sort: 'title', dir: 'desc' },
    })
  })

  it('puts the old sort back when pressed again', () => {
    expect(pressMissing(pressMissing(start))).toEqual(start)
  })

  it('keeps a sort or direction chosen in between', () => {
    const on = pressMissing(start)
    expect(pressMissing({ ...on, sort: 'added' })).toEqual({ ...start, sort: 'added', dir: '' })
    expect(pressMissing({ ...on, dir: 'asc' })).toEqual({ ...start, sort: 'incomplete', dir: 'asc' })
  })

  it('only takes the filter off when it was set elsewhere', () => {
    expect(pressMissing({ ...start, completeness: 'behind' })).toEqual(start)
  })
})
