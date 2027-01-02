import type { ReactNode } from 'react'
import { Skeleton } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { StatsStandingDto } from '../../../api/stats'
import { Panel } from '../../../components/ui/Panel'
import { Rail } from '../../../components/ui/Rail'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { formatNumber, formatReadingTime } from '../../../format'
import { IconBookmark } from '../../../lib/icons'
import { StatsCover } from '../StatsCover'
import { StatsInsight } from '../StatsSection'
import { isPlainPress, useOpenNextChapter } from '../useOpenNextChapter'
import { finishGroup, sittingsLeft, type FinishGroup } from './finishGroups'

function BacklogNote({ backlog }: { backlog: StatsStandingDto['backlog'] }) {
  const unread = backlog.unreadChapters
  const backlogDuration = backlog.hoursAtPace !== null ? formatReadingTime(backlog.hoursAtPace * 3600) : null
  if (unread === 0) return null
  return (
    <p className="stats-panel-sub finish-next-backlog">
      {backlogDuration ? (
        <Trans>
          <Plural value={unread} one="# chapter" other="# chapters" /> you own but
          have not read. At your pace that is about {backlogDuration}.
        </Trans>
      ) : (
        <Trans>
          <Plural value={unread} one="# chapter" other="# chapters" /> you own but
          have not read.
        </Trans>
      )}
    </p>
  )
}

/** What it takes to reach the end of the nearest series: in sittings, else in time, else in chapters. */
function Nearest({ standing }: { standing: StatsStandingDto }) {
  const [nearest] = standing.finishNext
  const { title, left, etaSeconds, finishes } = nearest
  const sittings = sittingsLeft(nearest, standing.medianSittingSeconds)
  const way =
    sittings !== null ? (
      <Plural
        value={sittings}
        _1="One sitting"
        _2="Two sittings"
        _3="Three sittings"
        _4="Four sittings"
        _5="Five sittings"
        one="# sitting"
        other="# sittings"
      />
    ) : etaSeconds !== null ? (
      formatReadingTime(etaSeconds)
    ) : (
      <Plural value={left} one="# chapter" other="# chapters" />
    )
  return (
    <StatsInsight>
      {finishes ? (
        <Trans comment="The first part is what it takes, such as 'Three sittings', '1h 34m' or '17 chapters'">
          {way} and <em>{title}</em> is finished.
        </Trans>
      ) : (
        <Trans comment="The first part is what it takes, such as 'Three sittings', '1h 34m' or '17 chapters'">
          {way} and <em>{title}</em> is caught up.
        </Trans>
      )}
    </StatsInsight>
  )
}

/**
 * The started series, the shortest way to the end first. A press opens the next chapter; without `own`
 * (an admin looking at somebody else) it opens the series.
 */
export function FinishNext({
  standing,
  failed,
  own,
}: {
  /** Undefined while it loads. */
  standing: StatsStandingDto | undefined
  /** Takes the place of the shelf. */
  failed?: ReactNode
  own: boolean
}) {
  const { t } = useLingui()
  const { openNext, waiting } = useOpenNextChapter()
  if (standing && !failed && standing.finishNext.length === 0 && standing.backlog.unreadChapters === 0) return null

  const names: Record<FinishGroup, string> = {
    under2: t`Under two hours`,
    under3: t`Two to three hours`,
    longer: t`Longer`,
  }
  const items = standing?.finishNext ?? []
  return (
    <div>
      <SectionHeader icon={IconBookmark} title={t`Finish next`} />
      {failed ?? (
        <>
          {items.length > 0 && standing && <Nearest standing={standing} />}
          {(items.length > 0 || !standing) && (
            <Panel p="md">
              {standing ? (
                <Rail className="discover-rail finish-next" role="list">
                  {items.map((item, i) => {
                    const { seriesId, title, read, left, etaSeconds } = item
                    const group = finishGroup(item)
                    const starts = group !== null && (i === 0 || finishGroup(items[i - 1]) !== group)
                    const eta = etaSeconds !== null && formatReadingTime(etaSeconds)
                    const [readCount, total] = [formatNumber(read), formatNumber(read + left)]
                    return (
                      <div
                        key={seriesId}
                        role="listitem"
                        className="discover-rail-item finish-next-item"
                        data-starts={starts || undefined}
                      >
                        {group && <span className="finish-next-group">{starts && names[group]}</span>}
                        <StatsCover
                          seriesId={seriesId}
                          title={title}
                          coverUrl={item.coverUrl}
                          small={t`${readCount} / ${total}`}
                          end={eta && t`${eta} left`}
                          bar={{ value: read, max: read + left }}
                          tip={own ? t`Read ${title}` : title}
                          waiting={waiting === seriesId}
                          to={`/series/${seriesId}`}
                          onClick={(e) => {
                            if (!own || !isPlainPress(e)) return
                            e.preventDefault()
                            void openNext(seriesId)
                          }}
                        />
                      </div>
                    )
                  })}
                </Rail>
              ) : (
                <div className="finish-next-wait" aria-hidden>
                  {Array.from({ length: 10 }, (_, i) => (
                    <Skeleton key={i} className="finish-next-wait-cover" />
                  ))}
                </div>
              )}
            </Panel>
          )}
          {standing && <BacklogNote backlog={standing.backlog} />}
        </>
      )}
    </div>
  )
}
