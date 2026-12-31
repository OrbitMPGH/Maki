import { useState } from 'react'
import { Button, NumberInput, Stack, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import type { AnimeResume, SeriesAnimeResume } from '../../api/animeResume'
import { IconCheck, IconDeviceTv, IconX } from '../../lib/icons'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Callout } from '../ui/Callout'
import { Menu } from '../ui/Menu'
import { OverflowButton } from '../ui/OverflowButton'

/**
 * "Start where the anime ended": a callout saying which anime the reader finished, how far it
 * carries the manga, and where to pick reading back up. Presentational: every action is a prop
 * callback, so the series page and the Discover modal each wire it to their own mutations.
 *
 * `variant` decides how much it can do: `library` has a series to act on (mark watched, jump into
 * the reader, dismiss), `catalogue` only has the fact itself, plus a link into the library when the
 * manga happens to already be there.
 */
export function AnimeResumeCallout({
  resume,
  variant,
  onMarkWatched,
  onRead,
  readChapterId,
  onDismiss,
  pending,
  inLibrarySeriesId,
}: {
  resume: AnimeResume | SeriesAnimeResume
  variant: 'library' | 'catalogue'
  onMarkWatched?: (coveredTo: number) => void
  onRead?: () => void
  /** The chapter `onRead` opens, when that is known and on disk. */
  readChapterId?: number | null
  onDismiss?: () => void
  /** Which action is running, so only its button shows pending and the rest go disabled. */
  pending?: 'mark' | 'read' | 'dismiss' | null
  inLibrarySeriesId?: number | null
}) {
  const { t } = useLingui()
  const phone = usePhoneWidth()
  const [confirmOpen, setConfirmOpen] = useState(false)
  const { animeTitle, coveredTo, resumeAt, coveredLabel, nextLabel, nextFrom, nextTo, basis } = resume
  const unmarkedCount = 'unmarkedCount' in resume ? resume.unmarkedCount : undefined
  const [rangeEnd, setRangeEnd] = useState<number | string>(coveredTo)

  const copy =
    basis === 'seasonCount' && nextLabel ? (
      <Trans>
        You finished {animeTitle} ({coveredLabel}). That likely covers up to ch. {coveredTo};{' '}
        {nextLabel} adapts ch. {nextFrom} to {nextTo}. Start reading at ch. {resumeAt}, or watch{' '}
        {nextLabel} first.
      </Trans>
    ) : (
      <Trans>
        You finished {animeTitle}. The anime covers up to ch. {coveredTo}. Start reading at ch.{' '}
        {resumeAt}.
      </Trans>
    )

  const openConfirm = () => {
    setRangeEnd(coveredTo)
    setConfirmOpen(true)
  }

  const markTo = typeof rangeEnd === 'number' ? rangeEnd : Number(rangeEnd)
  const validRange = Number.isFinite(markTo) && markTo >= 1

  const confirmMark = () => {
    if (!validRange) return
    setConfirmOpen(false)
    onMarkWatched?.(markTo)
  }

  const actions =
    variant === 'library' ? (
      <>
        {unmarkedCount !== 0 && (
          <Button
            size="xs"
            variant="light"
            color="var(--anime)"
            onClick={openConfirm}
            loading={pending === 'mark'}
            disabled={!!pending && pending !== 'mark'}
          >
            <Trans>Mark ch. 1 to {coveredTo} watched</Trans>
          </Button>
        )}
        <Button size="xs" variant="default" data-read={readChapterId ?? undefined} onClick={onRead} loading={pending === 'read'} disabled={!!pending && pending !== 'read'}>
          <Trans>Read ch. {resumeAt}</Trans>
        </Button>
        <Button size="xs" variant="subtle" color="var(--neutral)" onClick={onDismiss} disabled={!!pending}>
          <Trans>Not this anime?</Trans>
        </Button>
      </>
    ) : inLibrarySeriesId != null ? (
      <Button component={Link} to={`/series/${inLibrarySeriesId}`} size="xs" variant="subtle" color="var(--anime)">
        <Trans>Open series</Trans>
      </Button>
    ) : undefined

  const confirm = variant === 'library' && (
    <ConfirmDialog
      opened={confirmOpen}
      onClose={() => setConfirmOpen(false)}
      title={validRange ? t`Mark ch. 1 to ${markTo} watched?` : t`Mark chapters watched?`}
      confirmLabel={t`Mark watched`}
      confirmDisabled={!validRange}
      tone="default"
      icon={IconDeviceTv}
      loading={pending === 'mark'}
      onConfirm={confirmMark}
      dirty={false}
    >
      <Stack gap="sm">
        <NumberInput
          label={t`Last chapter to mark watched`}
          value={rangeEnd}
          onChange={setRangeEnd}
          min={1}
          max={nextTo ?? coveredTo}
        />
        <Text size="xs" c="var(--ink-3)">
          <Trans>
            Watched chapters don't count toward your reading stats. If you have a connected
            tracker, this moves the manga entry there to the same chapter.
          </Trans>
        </Text>
      </Stack>
    </ConfirmDialog>
  )

  // Two short lines on a phone, the chapter first, with the whole of it and the other two actions in its menu.
  if (phone && variant === 'library') {
    return (
      <div className="anime-notice">
        <IconDeviceTv size={16} aria-hidden />
        <span className="anime-notice-text">
          <span className="anime-notice-reach">
            {basis === 'seasonCount' ? (
              <Trans>The anime likely covers up to ch. {coveredTo}</Trans>
            ) : (
              <Trans>The anime covers up to ch. {coveredTo}</Trans>
            )}
          </span>
          <span className="anime-notice-title">
            <Trans>You finished {animeTitle}</Trans>
          </span>
        </span>
        <Button size="compact-sm" variant="subtle" color="var(--anime)" data-read={readChapterId ?? undefined} onClick={onRead} loading={pending === 'read'} disabled={!!pending && pending !== 'read'}>
          <Trans>Read ch. {resumeAt}</Trans>
        </Button>
        <Menu position="bottom-end" withinPortal sheetTitle={animeTitle}>
          <Menu.Target>
            <OverflowButton disabled={!!pending} />
          </Menu.Target>
          <Menu.Dropdown>
            <Menu.Label>{copy}</Menu.Label>
            {unmarkedCount !== 0 && (
              <Menu.Item leftSection={<IconCheck size={16} />} onClick={openConfirm}>
                <Trans>Mark ch. 1 to {coveredTo} watched</Trans>
              </Menu.Item>
            )}
            <Menu.Item leftSection={<IconX size={16} />} onClick={onDismiss}>
              <Trans>Not this anime?</Trans>
            </Menu.Item>
          </Menu.Dropdown>
        </Menu>
        {confirm}
      </div>
    )
  }

  return (
    <Callout tone="anime" actions={actions}>
      {copy}
      {confirm}
    </Callout>
  )
}
