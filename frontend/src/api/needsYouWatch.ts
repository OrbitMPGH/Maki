import type { QueryClient } from '@tanstack/react-query'
import { NEEDS_YOU_KEY, type NeedsYouEntry, type NeedsYouSummary } from './needsYou'
import type { QueueItemDto } from './types'

const TROUBLE = ['Failed', 'RateLimited', 'AwaitingImport']

/**
 * Whether a queue push may change the needs-you list: an item gets a problem, one that had a problem moves on,
 * or something already waits that this change may settle. The steps of a healthy download do none of that, and
 * asking the server on each of them would reload the list every two seconds for as long as a queue runs.
 */
export function createNeedsYouWatch(queryClient: QueryClient) {
  const troubled = new Set<number>()

  return (item: Pick<QueueItemDto, 'id' | 'status' | 'errorKey'>): boolean => {
    if (TROUBLE.includes(item.status) || item.errorKey != null) {
      troubled.add(item.id)
      return true
    }

    if (item.status === 'Downloading') return false
    return troubled.delete(item.id) || somethingWaits(queryClient)
  }
}

/** Problems from before this page was opened are only known from the answers it already has. */
function somethingWaits(queryClient: QueryClient): boolean {
  const summary = queryClient.getQueryData<NeedsYouSummary>([...NEEDS_YOU_KEY, 'summary'])
  if (summary && summary.count > (summary.health ?? 0)) return true

  return queryClient
    .getQueriesData<NeedsYouEntry[]>({ queryKey: [...NEEDS_YOU_KEY, 'list'] })
    .some(([, entries]) => entries?.some((entry) => entry.area === 'activity' || entry.area === 'import'))
}
