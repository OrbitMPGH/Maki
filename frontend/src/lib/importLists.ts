import type { ImportListsStatusDto } from '../api/types'

/** How many entries of the lists wait for this reader: those no series was found for. An ignored one was their own choice. */
export function entriesWaiting(status: Pick<ImportListsStatusDto, 'skipped'> | undefined) {
  return status?.skipped.filter((entry) => entry.reason === 'Unmatched').length ?? 0
}
