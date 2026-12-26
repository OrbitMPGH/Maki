import type { ReactNode } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { hiddenPicksItem } from '../ui/hiddenPicks'
import { Thumb } from '../ui/Thumb'
import { useArchivePreview } from '../../api/hooks'
import { formatBytes } from '../../format'
import { BinNote } from '../BinNote'
import { PermanentDeleteFallback } from '../PermanentDeleteFallback'

/** Removing what is left on disk of an archived series. The series, its chapters and history stay. */
export function RemoveArchivedFilesDialog({
  opened,
  onClose,
  title,
  seriesId = null,
  coverUrl,
  hidden,
  onConfirm,
  onConfirmPermanent,
  loading,
}: {
  opened: boolean
  onClose: () => void
  title: ReactNode
  /** The one series, for what its files free. Null for several, which shows no size. */
  seriesId?: number | null
  /** The cover of the one series; left out for several. */
  coverUrl?: string | null
  /** Titles of the picks the list doesn't show. */
  hidden?: string[]
  onConfirm: () => void
  /** Set once the server said the files cannot go to the recycle bin: offers to delete them for good. */
  onConfirmPermanent?: () => void
  loading?: boolean
}) {
  const { t } = useLingui()
  const { data: preview } = useArchivePreview(seriesId, opened)
  const size = preview?.freeableBytes ? formatBytes(preview.freeableBytes) : null

  return (
    <ConfirmDialog
      opened={opened}
      onClose={onClose}
      title={title}
      media={coverUrl === undefined ? undefined : <Thumb src={coverUrl} width={40} />}
      confirmLabel={<Trans>Remove files</Trans>}
      onConfirm={onConfirm}
      loading={loading}
      items={[
        ...hiddenPicksItem(hidden),
        {
          effect: 'goes',
          label: size ? t`The files, ${size} to free` : t`The files`,
          note: <BinNote refused={onConfirmPermanent !== undefined} />,
        },
        {
          effect: 'stays',
          label: <Trans>Chapters, reading history and rating</Trans>,
          note: <Trans context="series">Restoring the series can download the chapters again.</Trans>,
        },
      ]}
    >
      {onConfirmPermanent && <PermanentDeleteFallback loading={loading} onConfirm={onConfirmPermanent} />}
    </ConfirmDialog>
  )
}
