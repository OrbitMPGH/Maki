import { Button, Checkbox, Group, Stack, Text } from '@mantine/core'
import { RatingScoreButtons } from './RatingScoreButtons'
import { useRatingFormat } from '../../api/ratings'
import { IconAdjustmentsHorizontal, IconArchive, IconTrash } from '../../lib/icons'
import { RatingPanelOpener } from './RatingPanelOpener'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Note } from '../ui/Note'
import { useRecycleBinDays } from '../../api/recycleBin'
import { useArchivePreview } from '../../api/hooks'
import { formatBytes } from '../../format'
import { PermanentDeleteFallback } from '../PermanentDeleteFallback'

export function ArchiveSeriesDialog({
  opened,
  onClose,
  title,
  seriesId = null,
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
  seriesId?: number | null
  removeFiles: boolean
  onRemoveFilesChange: (value: boolean) => void
  canRemoveFiles?: boolean
  onConfirm: () => void
  onConfirmPermanent?: () => void
  loading?: boolean
  leavingRating?:  {
    value: number | null; soFar: number | null; onChange: (rating: number | null) => void; breakdown?: Record<string, number> | null;
  }
}) {
  const { t } = useLingui()
  const binDays = useRecycleBinDays(opened && removeFiles)
  const { data: preview } = useArchivePreview(seriesId, opened)
  const sizeBytes = preview?.freeableBytes ?? 0
  const otherReaders = preview?.otherActiveReaders ?? 0
  const size = formatBytes(sizeBytes)
  const { format } = useRatingFormat(opened)
  const soFar = leavingRating?.soFar != null ? format(leavingRating.soFar) : null
  return (
    <ConfirmDialog
      opened={opened} onClose={onClose} title={t({ message: `Archive ${title}?`, context: 'series' })} confirmLabel={<Trans context="series">Archive</Trans>}
      tone={removeFiles && canRemoveFiles ? 'danger' : 'default'} icon={removeFiles && canRemoveFiles ? IconTrash : IconArchive} onConfirm={onConfirm} loading={loading}
    >
      <Stack gap="md">
        <Text size="sm" c="var(--ink-3)">
          <Trans context="series">
            Maki stops checking sources for new chapters and moves it to Archived. Your reading history,
            rating and chapters stay. You can restore it any time.
          </Trans>
        </Text>
        <Checkbox
          label={sizeBytes > 0 ? t`Also remove the files to free ${size}` : t`Also remove the files`} checked={removeFiles && canRemoveFiles}
          disabled={!canRemoveFiles} onChange={(e) => onRemoveFilesChange(e.currentTarget.checked)}
        />
        {removeFiles && canRemoveFiles && (
          <Text size="sm" c="var(--ink-3)">
            <Plural
              value={binDays}
              one="The files go to the recycle bin for # day and can be restored from Settings until then."
              other="The files go to the recycle bin for # days and can be restored from Settings until then."
            />
          </Text>
        )}
        {otherReaders > 0 && (
          <Note tone="warn">
            <Plural
              value={otherReaders}
              one="# other reader is partway through this series. Archiving stops new chapters for everyone."
              other="# other readers are partway through this series. Archiving stops new chapters for everyone."
            />
          </Note>
        )}
        {leavingRating && (
          <Stack gap={4}>
            <Text size="sm" c="var(--ink-3)">
              {soFar != null ? (<Trans>Want to rate it before it goes? You had it at {soFar} so far.</Trans>) : (<Trans>Want to rate it before it goes?</Trans>)}
            </Text>
            <RatingScoreButtons label={t`Your rating for ${title}`} value={leavingRating.value} soFar={leavingRating.soFar} onPick={leavingRating.onChange} />
            <Group gap="xs">
              {seriesId != null && leavingRating.breakdown !== undefined && (
                <RatingPanelOpener
                  panel={{ seriesId, value: leavingRating.value, finished: false, breakdown: leavingRating.breakdown, onChange: leavingRating.onChange, immediate: true }}
                  target={(toggle) => (
                    <Button size="compact-sm" variant="subtle" leftSection={<IconAdjustmentsHorizontal size={16} />} onClick={toggle}><Trans>Break it down</Trans></Button>
                  )}
                />
              )}
            </Group>
          </Stack>
        )}
        {onConfirmPermanent && removeFiles && canRemoveFiles && (<PermanentDeleteFallback loading={loading} onConfirm={onConfirmPermanent} />)}
      </Stack>
    </ConfirmDialog>
  )
}
