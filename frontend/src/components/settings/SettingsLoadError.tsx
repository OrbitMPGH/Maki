import { useLingui } from '@lingui/react/macro'
import { ListError, listState, type ListQuery } from '../ui/ListState'
import { SettingsRowsBlock } from './SettingsRow'

/** Why a card's settings are not there, with Retry, above rows that stay disabled without them. Nothing otherwise. */
export function SettingsLoadError({ query }: { query: ListQuery }) {
  const { t } = useLingui()
  if (listState(query) !== 'error') return null
  return (
    <SettingsRowsBlock>
      <ListError title={t`Couldn't load this section`} error={query.error} onRetry={query.refetch} retrying={query.isFetching} />
    </SettingsRowsBlock>
  )
}
