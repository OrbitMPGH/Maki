import { plural } from '@lingui/core/macro'

/** What removing a series says when some of its files are still on disk. */
export const filesLeftBehind = (count: number): string =>
  plural(count, {
    one: 'Series removed, but # file could not be deleted (locked or permission denied)',
    other: 'Series removed, but # files could not be deleted (locked or permission denied)',
  })

/** The same for archiving with its files. */
export const archivedFilesLeft = (count: number): string =>
  plural(count, {
    one: 'Archived, but # file could not be removed',
    other: 'Archived, but # files could not be removed',
  })

/** The same for removing the files of an archived series. */
export const filesNotRemoved = (count: number): string =>
  plural(count, { one: '# file could not be removed', other: '# files could not be removed' })
