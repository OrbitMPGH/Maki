import { memo } from 'react'
import {
  IconBellOff,
  IconDeviceMobileCheck,
  IconDownload,
  IconEyeOff,
} from '../../lib/icons'
import { Link } from 'react-router-dom'
import type { SeriesDto } from '../../api/types'
import { seriesDownloadStateVisual, seriesProgressVisual, seriesStatusGlyph, seriesStatusVisual, statusColor, statusOnColor } from './status'
import { coverSrcSet, COVER_CARD_SIZES } from '../../lib/coverSrcSet'
import { coverWaitStyle } from '../../lib/thumbhash'
import { useLabel } from '../../i18n-context'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { CoverCardMenu } from './CoverCardMenu'
import { useCardProgress } from '../../lib/cardProgress'
import { imageLoadedBefore, useImageReveal } from '../../lib/useImageReveal'
import { isPageScrolling } from '../../lib/pageScrolling'
import { webkit } from '../../lib/webkit'
import { ProgressBar } from './ProgressBar'

/** What a library entry offers while the server is out of reach. */
export type OfflineAvailability = 'saved' | 'unavailable'

/**
 * Poster card for the library grid: cover art is the hero, with a bottom
 * scrim carrying the title, a download-progress bar and counts. Doubles as a
 * selection target in bulk mode.
 *
 * Deliberately built from plain elements + CSS classes rather than Mantine's Badge/Tooltip/
 * RingProgress/Checkbox: a library grid mounts hundreds of these at once, and each Mantine
 * component carries styles-api resolution per instance (and Tooltip a floating-ui instance),
 * which is what made a big library jerky to scroll. Same reason there is no `backdrop-filter`
 * on the badges: each one is a compositor layer the browser re-samples every scrolled frame.
 *
 * Memoized, so a keystroke in the library filter doesn't reconcile every card. Keep the props
 * stable at the call site (`onToggle` takes the id so one callback serves the whole grid).
 */
export const CoverCard = memo(function CoverCard({
  series,
  selectMode,
  selected,
  readTracking,
  onToggle,
  offline,
  menu = false,
  eager = false,
}: {
  series: SeriesDto
  selectMode: boolean
  selected: boolean
  /**
   * Only while offline: `saved` marks a series with chapters on this device, `unavailable` one whose
   * page this device holds no copy of, which is dimmed and says so in place of its chapter count.
   */
  offline?: OfflineAvailability
  /**
   * Whether read progress is meaningful: Kavita is connected, or the built-in reader has been
   * used. Hides the read ring otherwise, so a stale ReadingState row from a Kavita connection
   * that has since been removed doesn't linger on the card.
   */
  readTracking: boolean
  onToggle: (id: number, shiftKey?: boolean) => void
  /** The library grid's menu button. Hidden in select mode and offline, where its actions cannot run. */
  menu?: boolean
  /** Hints the browser to load above-the-fold covers immediately with high priority. */
  eager?: boolean
}) {
  const renderLabel = useLabel()
  const { t } = useLingui()
  const progressMode = useCardProgress()
  const coverSeen = imageLoadedBefore(series.coverUrl)
  const coverReveal = useImageReveal(series.coverUrl, eager || coverSeen)
  // Decoding at once saves a blank frame when a filter brings a card back into view. A row mounted by
  // scrolling is still off screen, and Safari would decode it on the main thread, mid-scroll.
  const decodeAtOnce = coverSeen && !(webkit && isPageScrolling())
  const download = seriesDownloadStateVisual(series)
  const status = seriesStatusVisual(series.status)
  const statusLabel = renderLabel(status.label)
  const StatusGlyph = seriesStatusGlyph(series.status)
  // Shared with the list row (`SeriesRow`) so the two views can never report different numbers
  // for the same series.
  const { total, nothingWanted, have, obtained, readable, waiting, readPct, unread, read } = seriesProgressVisual(
    series,
    readTracking,
  )
  // The "Series cards" setting moves reading from the ring round the disc onto the bar. That goes for
  // every cover, started or not, so one library never mixes the two bars. With nothing tracking
  // reading at all, they all stay download bars.
  const readsOnBar = progressMode === 'reading' && readTracking && total > 0
  const { newChapterCount = 0 } = series
  // No total at all means no source has listed a chapter yet; "0 of ?" left that to be guessed.
  // With the "N new" pill beside it the long form ran out of room ("30 of ..."), so it goes compact.
  const showsNew = offline !== 'unavailable' && newChapterCount > 0
  const countLabel =
    total > 0
      ? showsNew
        ? (
            <>
              {have}
              <span className="cover-count-total">/{total}</span>
            </>
          )
        : t`${have} of ${total}`
      : have > 0
        ? plural(have, { one: '# chapter', other: '# chapters' })
        : t`No chapters`
  const newTip = plural(newChapterCount, { one: '# new chapter to read', other: '# new chapters to read' })
  const savedTip = t`Saved on this device`
  const countTip = nothingWanted
    ? plural(total, {
        one: '# chapter listed, none wanted, nothing will download',
        other: '# chapters listed, none wanted, nothing will download',
      })
    : total === 0
      ? t`No source has listed this series' chapters yet, so there is no total to count against.`
      : undefined
  // Only a download in progress earns the left corner; queued is a list-view and series-page fact.
  const downloading = series.downloadingCount > 0
  const downloadTip = downloading && download ? renderLabel(download.label) : null
  // Read progress wraps the status disc, so a cover carries one mark for both. Read through closes
  // the ring; the disc keeps its status glyph.
  const showsReadRing = !readsOnBar && readPct !== null && readPct > 0
  const readThrough = showsReadRing && unread === 0
  // On the bar, reading is drawn as a share of the whole series, so it can pass what is downloaded.
  // Downloaded chapters switched off and not read (specials inside a volume) are not left to read.
  const readTotal = total - (obtained - readable)
  const readTip = readThrough ? t`All downloaded chapters read` : t`${{ readChapterCount: read }} of ${{ have: readable }} downloaded read`
  const notMonitoredTip = t`Not monitored`
  const mutedTip = t`Notifications muted`
  const statusOnly = series.monitored ? statusLabel : t`${statusLabel}, not monitored`
  const statusTip = showsReadRing ? t`${statusOnly}. ${readTip}` : statusOnly

  // The bar's numbers on hover, read included whenever reading is tracked.
  const barTip =
    total === 0
      ? undefined
      : read !== null
        ? t`${have} of ${total} downloaded, ${read} read`
        : t`${have} of ${total} downloaded`

  // With no total the bar would only ever read 0%; it keeps its space so the grid holds still.
  // The wrapper is a taller hover target for the tooltip than the 4px bar.
  const bar = (
    <div className="cover-bar-hit" data-empty={total === 0 || undefined} data-tip={barTip}>
      {readsOnBar ? (
        <ProgressBar
          kind="read"
          value={read ?? 0}
          max={readTotal}
          rest={nothingWanted ? 0 : Math.min(unread ?? readable, have)}
          className="cover-bar"
        />
      ) : (
        <ProgressBar kind="disk" value={nothingWanted ? 0 : have} max={total} rest={waiting} className="cover-bar" />
      )}
    </div>
  )

  const card = (
    <Link
      to={`/series/${series.id}`}
      className="cover-card"
      style={series.coverAccent ? ({ '--series-accent': series.coverAccent } as React.CSSProperties) : undefined}
      data-series-id={series.id}
      data-selected={selected || undefined}
      data-offline={offline}
      role={selectMode ? 'checkbox' : undefined}
      aria-checked={selectMode ? selected : undefined}
      onClick={(e) => {
        if (selectMode) {
          e.preventDefault()
          onToggle(series.id, e.shiftKey)
        }
      }}
      onKeyDown={(e) => {
        if (selectMode && e.key === ' ') {
          e.preventDefault()
          onToggle(series.id)
        }
      }}
    >
      <div className="cover-poster" style={coverWaitStyle(series.coverUrl)}>
        {series.coverUrl ? (
          <img
            {...coverReveal}
            src={series.coverUrl}
            srcSet={coverSrcSet(series.coverUrl)}
            sizes={COVER_CARD_SIZES}
            alt=""
            loading={eager || coverSeen ? 'eager' : 'lazy'}
            fetchPriority={eager ? 'high' : undefined}
            decoding={decodeAtOnce ? 'sync' : 'async'}
          />
        ) : (
          <div className="cover-placeholder" aria-hidden>{series.displayTitle}</div>
        )}
        <div className="cover-scrim" />

        <span className="cover-check" data-visible={selectMode || undefined} data-checked={selected || undefined} aria-hidden />

        {/* Ahead of the corner marks in the DOM so the link's accessible name starts with the title. */}
        <div className="cover-meta">
          {/* The tooltip stays the canonical title, so the name the folder on disk and search
              use is still reachable when a language preference has moved the label off it. */}
          <span className="cover-title" title={series.title}>
            {series.displayTitle}
          </span>
          <div className="cover-row">
            {offline === 'unavailable' ? (
              <span className="cover-row-count">{t`Not available offline`}</span>
            ) : (
              <span className="cover-row-count" data-nothing-wanted={nothingWanted || undefined} data-tip={countTip}>
                {countLabel}
              </span>
            )}
            {showsNew && (
              <span className="cover-new" data-tip={newTip}>
                {plural(newChapterCount, { one: '# new', other: '# new' })}
              </span>
            )}
          </div>
          {bar}
        </div>

        <div className="cover-corners">
          <div className="cover-corner cover-corner-left">
            {offline === 'saved' && (
              <span className="cover-state" data-tone="saved" data-tip={savedTip} role="img" aria-label={savedTip}>
                <IconDeviceMobileCheck size={13} />
              </span>
            )}
            {downloadTip && (
              <span className="cover-state" data-tone="info" data-tip={downloadTip} role="img" aria-label={downloadTip}>
                <IconDownload size={13} />
              </span>
            )}
          </div>

          <div className="cover-corner cover-corner-right">
            {/* Only the exception: monitored is the normal case, and a mark for it is noise. */}
            {!series.monitored && (
              <span
                className="cover-badge cover-badge-circle"
                data-mark="unmonitored"
                data-tip={notMonitoredTip}
                role="img"
                aria-label={notMonitoredTip}
              >
                <IconEyeOff size={16} />
              </span>
            )}
            {/* Only when muted: the other three modes are the normal case and would be noise. */}
            {series.notificationMode === 'Muted' && (
              <span
                className="cover-badge cover-badge-circle"
                data-dim
                data-tip={mutedTip}
                role="img"
                aria-label={mutedTip}
              >
                <IconBellOff size={16} />
              </span>
            )}
            {/* Last in the row so it holds the corner; the eye and bell only show on hover. */}
            <span
              className="cover-state"
              data-tone="status"
              data-unmonitored={!series.monitored || undefined}
              data-read={readThrough ? 'all' : showsReadRing ? 'part' : undefined}
              data-tip={statusTip}
              role="img"
              aria-label={statusTip}
              style={
                {
                  '--tone': statusColor(status.color),
                  '--tone-on': statusOnColor(status.color),
                  '--ring-pct': showsReadRing ? `${readThrough ? 100 : readPct}%` : undefined,
                } as React.CSSProperties
              }
            >
              <StatusGlyph size={13} />
            </span>
          </div>
        </div>
      </div>
    </Link>
  )

  if (!menu) return card
  return (
    <div className="reading-card library-card" data-reflow={`series:${series.id}`}>
      {card}
      {!selectMode && !offline && <CoverCardMenu series={series} />}
    </div>
  )
})
