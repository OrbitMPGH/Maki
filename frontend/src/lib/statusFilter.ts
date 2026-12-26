import type { LibraryFilterSpec } from '../api/types'

type StatusFields = Pick<LibraryFilterSpec, 'status' | 'statuses'>

/**
 * The statuses a Library filter includes, empty for any. The one place that knows filters, and views
 * a tab remembers, from before several could be picked: those have a single `status`.
 */
export function statusesOf({ status, statuses }: Partial<StatusFields>): string[] {
  if (statuses?.length) return statuses
  return status && status !== 'all' ? [status] : []
}

/**
 * Both fields for a filter about to be saved. An older build reads `status` alone, so several picked
 * leave it at "all": there the filter shows too much rather than nothing.
 */
export function statusFields(statuses: string[]): StatusFields {
  return { status: statuses.length === 1 ? statuses[0] : 'all', statuses }
}
