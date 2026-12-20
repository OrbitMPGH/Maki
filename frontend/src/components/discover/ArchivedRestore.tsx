import { useState } from 'react'
import { Button, type ButtonProps } from '@mantine/core'
import { IconArchiveOff } from '../../lib/icons'
import { Trans } from '@lingui/react/macro'
import { useRestoreSeries, useSeriesDetail } from '../../api/hooks'
import { useSeriesLookup } from '../../api/seriesLookup'
import { useAuth } from '../../auth/AuthProvider'
import { RestoreSeriesDialog } from '../series/RestoreSeriesDialog'
import { showRestoreResult } from '../series/restoreToast'

export function useIsArchivedSeries(seriesId: number | null | undefined): boolean {
  const { data: lookup } = useSeriesLookup()
  if (seriesId == null) return false
  return lookup?.find((s) => s.id === seriesId)?.archived ?? false
}

export function RestoreArchivedButton({ seriesId, onRestored, ...buttonProps }: { seriesId: number; onRestored?: () => void } & Omit<ButtonProps, 'onClick' | 'loading' | 'children'>) {
  const { can } = useAuth()
  const restore = useRestoreSeries()
  const { data: series } = useSeriesDetail(seriesId)
  const [asking, setAsking] = useState(false)
  if (!can('ArchiveSeries')) return null
  const run = (redownloadRemoved: boolean) =>
    restore.mutate(
      { id: seriesId, redownloadRemoved },
      {
        onSuccess: (result) => { setAsking(false); showRestoreResult(result, redownloadRemoved); onRestored?.() },
      },
    )
  return (
    <>
      <Button
        leftSection={<IconArchiveOff size={16} />} loading={restore.isPending}
        onClick={() => series && series.chapterFileCount === 0 && series.removedChapterCount > 0 ? setAsking(true) : run(false) } {...buttonProps}
      >
        <Trans context="series">Restore</Trans>
      </Button>
      <RestoreSeriesDialog opened={asking} onClose={() => setAsking(false)} seriesId={seriesId} canDownload={can('DownloadChapters')} loading={restore.isPending} onRestore={run} />
    </>
  )
}
