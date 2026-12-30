import type { QueryClient } from '@tanstack/react-query'
import { seriesRequestsQuery, type SeriesRequest } from '../../api/requests'

/** Puts an answer of the server into the list at once, so the tabs count it before the refetch lands. */
export function storeRequest(queryClient: QueryClient, request: SeriesRequest) {
  queryClient.setQueryData(seriesRequestsQuery('all').queryKey, (list) =>
    list?.map((r) => (r.id === request.id ? request : r)),
  )
}
