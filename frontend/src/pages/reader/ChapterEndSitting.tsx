import { Button, Group } from '@mantine/core'
import { useEffect } from 'react'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { serverChapterLabel } from '../../format'
import { IconAlertTriangle, IconArrowBackUp, IconArrowRight, IconHome } from '../../lib/icons'
import { leftIn, passSeries, secondsOf, unpassSeries, useSitting } from '../../lib/sitting'
import { chapterSpan, lengthText, minutesOf } from '../../lib/sittingText'
import type { NextStop } from './useNextStop'

/**
 * The end screen's last part in a sitting, where a chapter on its own has the next chapter: the next
 * series, or the end of the list. `own` is what the finished chapter's series still has.
 */
export default function ChapterEndSitting({
  seriesTitle,
  next,
  own,
  rtl,
  early,
  leaving,
  onNext,
  onStay,
}: {
  seriesTitle: string
  /** The first chapter of the next series, or null when the list is through. */
  next: NextStop | null
  own: NextStop | null
  rtl: boolean
  early: boolean
  leaving: boolean
  onNext: (chapterId: number) => void
  onStay: () => void
}) {
  const { t } = useLingui()
  const { sitting, passed } = useSitting()
  // Back on the page, nothing is passed over any more.
  useEffect(() => {
    if (leaving) unpassSeries(true)
  }, [leaving])

  const lastPassed = sitting?.series.find((s) => s.id === passed[passed.length - 1])
  const passedTitle = lastPassed?.title
  const ownLabel = own?.label ? serverChapterLabel(own.label, false) : null
  const forwardKey = rtl ? '←' : '→'

  const rest = (
    <Group className="reader-end-sitting-quiet">
      {lastPassed && (
        <Button
          variant="subtle"
          color="gray"
          className="reader-end-quiet"
          leftSection={<IconArrowBackUp size={16} />}
          onClick={() => unpassSeries()}
        >
          {/* One child, or the button's flex box drops the spaces around the title. */}
          <span>
            <Trans>
              Back to <span className="reader-end-own-title">{passedTitle}</span>
            </Trans>
          </span>
        </Button>
      )}
      {own && (
        <Button variant="subtle" color="gray" className="reader-end-quiet" onClick={() => onNext(own.chapterId)}>
          <span>
            {ownLabel ? (
              <Trans>
                Go on with <span className="reader-end-own-title">{seriesTitle}</span>, {ownLabel}
              </Trans>
            ) : (
              <Trans>
                Go on with <span className="reader-end-own-title">{seriesTitle}</span>
              </Trans>
            )}
          </span>
        </Button>
      )}
      <Button variant="subtle" color="gray" className="reader-end-quiet" onClick={onStay}>
        <Trans>Stay here</Trans>
      </Button>
    </Group>
  )

  const [gapFrom, gapTo] = own?.skips ?? [0, 0]
  const gap = own?.skips && (
    <span className="reader-end-gap">
      <IconAlertTriangle size={18} aria-hidden />
      <span>
        {gapFrom === gapTo ? (
          <Trans>
            Chapter {gapFrom} of {seriesTitle} isn't downloaded.
          </Trans>
        ) : (
          <Trans>
            Chapters {gapFrom} to {gapTo} of {seriesTitle} aren't downloaded.
          </Trans>
        )}
      </span>
    </span>
  )

  if (next) {
    const chapters = leftIn(sitting).find((s) => s.id === next.seriesId)?.chapters ?? []
    const seconds = secondsOf(chapters)
    const span = chapterSpan(chapters)
    const length = seconds === null ? '' : lengthText(minutesOf(seconds))
    return (
      <div className="reader-end-next reader-end-sitting" data-cover={next.coverUrl ? '' : undefined}>
        {next.coverUrl && <img key={next.coverUrl} className="reader-end-cover mv-fade" src={next.coverUrl} alt="" />}
        <div className="reader-end-sitting-text">
          <div className="reader-end-sitting-name" aria-live="polite">
            <span className="reader-end-eyebrow">
              <Trans>Next in this sitting</Trans>
            </span>
            <span className="reader-end-next-label">{next.seriesTitle}</span>
            <span className="reader-end-note">
              {seconds === null ? (
                span
              ) : (
                <Trans>
                  {span}, about {length}
                </Trans>
              )}
            </span>
          </div>
          <Group gap="xs" mt="md">
            <Button onClick={() => onNext(next.chapterId)} rightSection={<IconArrowRight size={16} />}>
              <Trans>Turn the page</Trans>
            </Button>
            <Button variant="default" className="reader-end-skip" onClick={() => passSeries(next.seriesId)}>
              <Trans>Skip</Trans>
            </Button>
          </Group>
        </div>
        <div className="reader-end-sitting-rest">
          {gap}
          {rest}
          <span className="reader-end-hint">
            {early ? (
              <Trans>{forwardKey} or Space opens it, Esc goes back to the page.</Trans>
            ) : (
              <Trans>{forwardKey} or Space opens it, Esc goes back to the series.</Trans>
            )}
          </span>
        </div>
      </div>
    )
  }

  const count = sitting?.done.length ?? 0
  const read = plural(count, { one: '# chapter', other: '# chapters' })
  const time = sitting && sitting.seconds > 0 ? lengthText(minutesOf(sitting.seconds)) : null
  return (
    <div className="reader-end-next">
      <span className="reader-end-next-label">
        {sitting?.whole && passed.length === 0 ? <Trans>You're caught up</Trans> : <Trans>That was the last one in this sitting</Trans>}
      </span>
      {count > 0 && <span className="reader-end-note">{time ? t`${read} in ${time}` : read}</span>}
      <Group gap="xs" mt="md" mb="xs">
        <Button component={Link} to="/home" leftSection={<IconHome size={16} />}>
          <Trans>Home</Trans>
        </Button>
      </Group>
      {gap}
      {rest}
    </div>
  )
}
