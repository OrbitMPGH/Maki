import { notifications, okToast } from '../../lib/toast'
import { Plural, Trans } from '@lingui/react/macro'
import type { RestoreSeriesResponse } from '../../api/types'

export function showRestoreResult({ queued, queueError }: RestoreSeriesResponse, redownload: boolean) {
  if (queueError) {
    notifications.show({
      color: 'var(--warn)', autoClose: 8000, message: (<Trans context="series">Restored to the library, but the removed chapters were not queued: {queueError}</Trans>),
    })
    return
  }
  okToast(redownload ? (
      <Plural
        value={queued}
        context="series"
        one="Restored to the library, # chapter queued"
        other="Restored to the library, # chapters queued"
      />
    ) : (<Trans context="series">Restored to the library</Trans>))
}

export function showBulkRestoreQueued(queued: number, queueError: string | null) {
  if (queueError) { notifications.show({ color: 'var(--warn)', autoClose: 8000, message: <Trans>Some removed chapters were not queued: {queueError}</Trans>, }); return }
  okToast(<Plural value={queued} one="Queued # removed chapter" other="Queued # removed chapters" />)
}
