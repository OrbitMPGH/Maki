import { plural } from '@lingui/core/macro'

/** What removing a series says when some of its files are still on disk. */
export const filesLeftBehind = (count: number): string =>
  plural(count, {
    one: 'Series removed, but # file could not be deleted (locked or permission denied)',
    other: 'Series removed, but # files could not be deleted (locked or permission denied)',
  })
