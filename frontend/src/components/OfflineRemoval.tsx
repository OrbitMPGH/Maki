import { Plural, useLingui } from '@lingui/react/macro'
import { formatBytes } from '../format'
import { IconDeviceMobile } from '../lib/icons'
import { notifications } from '../lib/toast'
import { holdChaptersOffline } from '../pwa/offlineChapters'
import { ConfirmDialog } from './ui/ConfirmDialog'

/**
 * Removes one saved chapter from this device at once and offers Undo. Its pages stay until the toast
 * goes, so Undo works offline and brings an Automatic chapter back as Automatic.
 */
export function useRemoveOfflineChapter() {
  const { t } = useLingui()
  return (chapterId: number, label: string, seriesTitle: string) => {
    let toastId: string | undefined
    // Saved again by hand while the toast is up: the removal is off, so its Undo goes too.
    const removal = holdChaptersOffline([chapterId], () => {
      if (toastId !== undefined) notifications.hide(toastId)
    })
    if (!removal) return
    toastId = notifications.undo({
      name: seriesTitle,
      icon: IconDeviceMobile,
      did: t`${label} removed from this device`,
      onUndo: () => removal.undo(),
      onKeep: () => void removal.commit().catch(() => {}),
    })
  }
}

/** The question before a whole saved series leaves this device, from Offline reading or the series page. */
export function RemoveOfflineSeriesDialog({
  opened,
  onClose,
  onConfirm,
  seriesTitle,
  chapterCount,
  bytes,
}: {
  opened: boolean
  onClose: () => void
  onConfirm: () => void
  seriesTitle: string
  chapterCount: number
  bytes: number
}) {
  const { t } = useLingui()
  const size = formatBytes(bytes)
  return (
    <ConfirmDialog
      opened={opened}
      onClose={onClose}
      title={t`Remove ${seriesTitle} from this device?`}
      confirmLabel={<Plural value={chapterCount} one="Remove # chapter" other="Remove # chapters" />}
      onConfirm={onConfirm}
    >
      <Plural
        value={chapterCount}
        one={`Its saved chapter, ${size}, leaves this device and has to be saved again to read offline. Nothing changes on the server.`}
        other={`Its # saved chapters, ${size}, leave this device and have to be saved again to read offline. Nothing changes on the server.`}
      />
    </ConfirmDialog>
  )
}
