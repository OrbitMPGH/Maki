import type { ReactNode } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { hiddenPicksItem } from '../ui/hiddenPicks'
import { Thumb } from '../ui/Thumb'
import { useSeriesRemovalPreview } from '../../api/hooks'
import { formatBytes, formatNumber } from '../../format'
import { IconFileZip } from '../../lib/icons'
import { BinNote } from '../BinNote'
import { PermanentDeleteFallback } from '../PermanentDeleteFallback'

/** Taking series out of the library, with the one optional extra of deleting their files from disk. */
export function RemoveSeriesDialog({
  opened,
  onClose,
  title,
  seriesIds,
  coverUrl,
  hidden,
  confirmLabel,
  deleteFiles,
  onDeleteFilesChange,
  onConfirm,
  onConfirmPermanent,
  loading,
}: {
  opened: boolean
  onClose: () => void
  title: ReactNode
  /** Everything that goes, whether or not a filter shows it: the dialog adds up their chapters and files. */
  seriesIds: number[]
  /** The cover of the one series; left out for several. */
  coverUrl?: string | null
  /** Titles of the picks the list doesn't show. */
  hidden?: string[]
  /** Names what goes, such as "Remove 3 series". */
  confirmLabel?: ReactNode
  deleteFiles: boolean
  onDeleteFilesChange: (value: boolean) => void
  onConfirm: () => void
  /** Set once the server said the files cannot go to the recycle bin: offers to delete them for good. */
  onConfirmPermanent?: () => void
  loading?: boolean
}) {
  const { t } = useLingui()
  const { data, isPending } = useSeriesRemovalPreview(opened ? seriesIds : null)
  const several = seriesIds.length > 1
  const read = data?.readChapters ? formatNumber(data.readChapters) : null
  const size = data?.bytes ? formatBytes(data.bytes) : null

  const chaptersLabel = (n: number | undefined) => {
    if (n === undefined) return several ? t`The series and their chapters` : t`The series and its chapters`
    const label = several
      ? plural(n, { one: 'The series and their # chapter', other: 'The series and their # chapters' })
      : plural(n, { one: 'The series and its # chapter', other: 'The series and its # chapters' })
    return read ? t`${label}, ${read} read` : label
  }
  const filesLabel = (n: number | undefined) => {
    // Counted from the records: the files the folder holds besides them are named in the note.
    if (!n) return t`Files on disk`
    return size
      ? plural(n, { one: `# file, ${size}`, other: `# files, ${size}` })
      : plural(n, { one: '# file', other: '# files' })
  }

  return (
    <ConfirmDialog
      opened={opened}
      onClose={onClose}
      title={title}
      media={coverUrl === undefined ? undefined : <Thumb src={coverUrl} width={40} />}
      confirmLabel={confirmLabel ?? <Trans>Remove series</Trans>}
      onConfirm={onConfirm}
      loading={loading}
      items={[
        ...hiddenPicksItem(hidden),
        {
          effect: 'goes',
          count: isPending ? 'counting' : data?.chapters,
          label: chaptersLabel,
          note: (
            <Trans>
              Everyone's reading progress, bookmarks, notes and ratings go too. This can't be undone.
            </Trans>
          ),
        },
        { effect: 'stays', label: <Trans>Reading history in Stats</Trans> },
        {
          effect: 'choice',
          icon: IconFileZip,
          count: isPending ? 'counting' : data?.files,
          label: filesLabel,
          note: deleteFiles ? (
            <>
              <BinNote refused={onConfirmPermanent !== undefined} one={data?.files === 1} />{' '}
              {several ? (
                <Trans>Anything else in their folders goes too, unless another series uses it.</Trans>
              ) : (
                <Trans>Anything else in its folder goes too, unless another series uses it.</Trans>
              )}
            </>
          ) : (
            <Plural value={data?.files || 2} one="It stays on disk." other="They stay on disk." />
          ),
          choice: {
            value: deleteFiles ? 'delete' : 'keep',
            onChange: (value) => onDeleteFilesChange(value === 'delete'),
          },
        },
      ]}
    >
      {onConfirmPermanent && deleteFiles && (
        <PermanentDeleteFallback loading={loading} onConfirm={onConfirmPermanent} />
      )}
    </ConfirmDialog>
  )
}
