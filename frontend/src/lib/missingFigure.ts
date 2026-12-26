export interface SortChoice {
  sort: string
  /** Empty for the sort's own direction. */
  dir: 'asc' | 'desc' | ''
}

export interface MissingFigure extends SortChoice {
  completeness: string
  /** The sort Missing took the place of, put back when it is pressed again. */
  before: SortChoice | null
}

/**
 * One press on Library's Missing figure. It filters to series with missing chapters and sorts by most
 * missing; pressed again it takes the filter off and puts the old sort back, unless the sort was
 * changed in between.
 */
export function pressMissing({ completeness, sort, dir, before }: MissingFigure): MissingFigure {
  if (completeness !== 'behind') {
    return { completeness: 'behind', sort: 'incomplete', dir: '', before: { sort, dir } }
  }
  const kept = before !== null && sort === 'incomplete' && dir === '' ? before : { sort, dir }
  return { completeness: 'all', ...kept, before: null }
}
