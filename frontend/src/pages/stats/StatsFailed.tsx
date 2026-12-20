import { useLingui } from '@lingui/react/macro'
import { isOfflineUnavailable } from '../../api/client'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, type ListQuery } from '../../components/ui/ListState'

export function StatsFailed({ title, query, inCard }: { title: string; query: ListQuery; inCard?: boolean }) {
  const { t } = useLingui()
  if (isOfflineUnavailable(query.error)) return <EmptyState compact framed={!inCard} title={t`Not available offline`} />
  return <ListError title={title} error={query.error} onRetry={query.refetch} />
}
