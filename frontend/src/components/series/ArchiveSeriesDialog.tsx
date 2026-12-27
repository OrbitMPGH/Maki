import { Button, Group, Stack, Text } from '@mantine/core'
import { RatingScoreButtons } from './RatingScoreButtons'
import { useRatingFormat } from '../../api/ratings'
import { IconAdjustmentsHorizontal, IconArchive, IconFileZip, IconPlayerPause, IconTrash } from '../../lib/icons'
import { RatingPanelOpener } from './RatingPanelOpener'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { hiddenPicksItem } from '../ui/hiddenPicks'
import { Thumb } from '../ui/Thumb'
import { useArchivePreview } from '../../api/hooks'
import { formatBytes } from '../../format'
import { BinNote } from '../BinNote'
import { PermanentDeleteFallback } from '../PermanentDeleteFallback'

/** Moving a series out of the library, with the one optional extra of removing its files from disk. */
export function ArchiveSeriesDialog({
  opened,
  onClose,
  title,
  seriesId = null,
  count = 1,
  hidden,
  coverUrl,
  removeFiles,
  onRemoveFilesChange,
  canRemoveFiles = true,
  onConfirm,
  onConfirmPermanent,
  loading,
  leavingRating,
}: {
  opened: boolean
  onClose: () => void
  title: string
  /**
   * The one series being archived: the dialog then fetches what removing its files would free and
   * whether someone else is partway through it. Null for a bulk archive, which shows neither.
   */
  seriesId?: number | null
  /** How many series go. */
  count?: number
  /** Titles of the picks the list doesn't show. */
  hidden?: string[]
  /** The cover of the one series; left out for a bulk archive. */
  coverUrl?: string | null
  removeFiles: boolean
  onRemoveFilesChange: (value: boolean) => void
  /** DeleteSeries: removing the files is a delete, so without it the files are only named as staying. */
  canRemoveFiles?: boolean
  onConfirm: () => void
  /** Set once the server said the files cannot go to the recycle bin: offers to delete them for good. */
  onConfirmPermanent?: () => void
  loading?: boolean
  /**
   * Offered when the caller is leaving a part-read series without a rating. "Dropped at ch. 80, it's
   * a 4" is a real verdict, so the score picked here becomes the rating when the archive goes through.
   */
  leavingRating?: {
    value: number | null
    soFar: number | null
    onChange: (rating: number | null) => void
    /** The stored category scores, to offer the breakdown. */
    breakdown?: Record<string, number> | null
  }
}) {
  const { t } = useLingui()
  const { data: preview } = useArchivePreview(seriesId, opened)
  const otherReaders = preview?.otherActiveReaders ?? 0
  const size = preview?.freeableBytes ? formatBytes(preview.freeableBytes) : null
  const removing = removeFiles && canRemoveFiles
  const filesLabel = size ? t`Files, ${size} to free` : t`Files`
  const { format } = useRatingFormat(opened)
  const soFar = leavingRating?.soFar != null ? format(leavingRating.soFar) : null

  return (
    <ConfirmDialog
      opened={opened}
      onClose={onClose}
      title={t({ message: `Archive ${title}?`, context: 'series' })}
      media={coverUrl === undefined ? undefined : <Thumb src={coverUrl} width={40} />}
      context={
        count > 1 ? (
          <Trans context="series">You can restore them any time</Trans>
        ) : (
          <Trans context="series">You can restore it any time</Trans>
        )
      }
      confirmLabel={<Trans context="series">Archive</Trans>}
      // Archiving keeps everything; only removing the files with it is a delete.
      tone={removing ? 'danger' : 'default'}
      icon={removing ? IconTrash : IconArchive}
      items={[
        ...hiddenPicksItem(hidden),
        {
          effect: 'note',
          icon: IconPlayerPause,
          label: <Trans>No new chapters for anyone</Trans>,
          note:
            otherReaders > 0 ? (
              <Plural
                value={otherReaders}
                one="# other reader is partway through this series."
                other="# other readers are partway through this series."
              />
            ) : (
              <Trans>Maki stops checking the sources.</Trans>
            ),
        },
        { effect: 'stays', label: <Trans>History, rating and chapters</Trans> },
        canRemoveFiles
          ? {
              effect: 'choice',
              icon: IconFileZip,
              label: filesLabel,
              note: removing ? <BinNote refused={onConfirmPermanent !== undefined} /> : <Trans>They stay on disk.</Trans>,
              choice: {
                value: removing ? 'delete' : 'keep',
                onChange: (value) => onRemoveFilesChange(value === 'delete'),
                deleteLabel: t`Remove`,
              },
            }
          : { effect: 'stays', label: <Trans>Files</Trans> },
      ]}
      onConfirm={onConfirm}
      loading={loading}
    >
      {(leavingRating || (onConfirmPermanent && removing)) && (
      <Stack gap="md">
        {leavingRating && (
          <Stack gap={4}>
            <Text size="sm" c="var(--ink-3)">
              {soFar != null ? (
                <Trans>Want to rate it before it goes? You had it at {soFar} so far.</Trans>
              ) : (
                <Trans>Want to rate it before it goes?</Trans>
              )}
            </Text>
            <RatingScoreButtons
              label={t`Your rating for ${title}`}
              value={leavingRating.value}
              soFar={leavingRating.soFar}
              onPick={leavingRating.onChange}
            />
            <Group gap="xs">
              {seriesId != null && leavingRating.breakdown !== undefined && (
                <RatingPanelOpener
                  panel={{
                    seriesId,
                    value: leavingRating.value,
                    finished: false,
                    breakdown: leavingRating.breakdown,
                    onChange: leavingRating.onChange,
                    immediate: true,
                  }}
                  target={(toggle) => (
                    <Button size="compact-sm" variant="subtle" leftSection={<IconAdjustmentsHorizontal size={16} />} onClick={toggle}>
                      <Trans>Break it down</Trans>
                    </Button>
                  )}
                />
              )}
            </Group>
          </Stack>
        )}
        {onConfirmPermanent && removing && (
          <PermanentDeleteFallback loading={loading} onConfirm={onConfirmPermanent} />
        )}
      </Stack>
      )}
    </ConfirmDialog>
  )
}
