import { Plural, useLingui } from '@lingui/react/macro'
import { formatBytes } from '../format'
import { notifications } from '../lib/toast'
import { holdChaptersOffline } from '../pwa/offlineChapters'
import { ConfirmDialog } from './ui/ConfirmDialog'

export function useRemoveOfflineChapter() {
  const { t } = useLingui()
  return (chapterId: number, label: string, seriesTitle: string) => {
    let toastId: string | undefined
    const removal = holdChaptersOffline([chapterId], () => { if (toastId !== undefined) notifications.hide(toastId) })
    if (!removal) return
    toastId = notifications.undo({
      message: t`Removed ${label} of ${seriesTitle} from this device.`, onUndo: () => void removal.undo().catch(() => {}), onKeep: () => void removal.commit().catch(() => {}),
    })
  }
}

export function RemoveOfflineSeriesDialog({ opened, onClose, onConfirm, seriesTitle, chapterCount, bytes }:  { opened: boolean; onClose: () => void; onConfirm: () => void; seriesTitle: string; chapterCount: number; bytes: number }) {
  const { t } = useLingui()
  const size = formatBytes(bytes)
  return (
    <ConfirmDialog
      opened={opened} onClose={onClose} title={t`Remove ${seriesTitle} from this device?`}
      confirmLabel={<Plural value={chapterCount} one="Remove # chapter" other="Remove # chapters" />} onConfirm={onConfirm}
    >
      <Plural
        value={chapterCount}
        one={`Its saved chapter, ${size}, leaves this device and has to be saved again to read offline. Nothing changes on the server.`}
        other={`Its # saved chapters, ${size}, leave this device and have to be saved again to read offline. Nothing changes on the server.`}
      />
    </ConfirmDialog>
  )
}
