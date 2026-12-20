import { memo } from 'react'
import { IconBellOff, IconDeviceMobileCheck, IconDownload, IconEyeOff } from '../../lib/icons'
import { Link } from 'react-router-dom'
import type { SeriesDto } from '../../api/types'
import { seriesDownloadStateVisual, seriesProgressVisual, seriesStatusGlyph, seriesStatusVisual, statusColor, statusOnColor } from './status'
import { coverSrcSet, COVER_CARD_SIZES } from '../../lib/coverSrcSet'
import { useLabel } from '../../i18n-context'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { CoverCardMenu } from './CoverCardMenu'
import { useCardProgress } from '../../lib/cardProgress'
import { imageLoadedBefore, useImageReveal } from '../../lib/useImageReveal'

export type OfflineAvailability = 'saved' | 'unavailable'
export const CoverCard = memo(function CoverCard({ series, selectMode, selected, readTracking, onToggle, offline, menu = false, eager = false }:  {
  series: SeriesDto; selectMode: boolean; selected: boolean; offline?: OfflineAvailability; readTracking: boolean;
  onToggle: (id: number, shiftKey?: boolean) => void; menu?: boolean; eager?: boolean;
}) {
  const renderLabel = useLabel()
  const { t } = useLingui()
  const progressMode = useCardProgress()
  const coverSeen = imageLoadedBefore(series.coverUrl)
  const coverReveal = useImageReveal(series.coverUrl, eager || coverSeen)
  const download = seriesDownloadStateVisual(series)
  const status = seriesStatusVisual(series.status)
  const statusLabel = renderLabel(status.label)
  const StatusGlyph = seriesStatusGlyph(series.status)
  const { total, nothingWanted, have, readable, pct, complete, readPct, unread, read } = seriesProgressVisual(series, readTracking)
  const readsOnBar = progressMode === 'reading' && total > 0 && read !== null
  const { readChapterCount, newChapterCount = 0 } = series
  const showsNew = offline !== 'unavailable' && newChapterCount > 0
  const countLabel =
    total > 0
      ? showsNew ? (<> {have} <span className="cover-count-total">/{total}</span> </>) : t`${have} of ${total}`
      : have > 0 ? plural(have, { one: '# chapter', other: '# chapters' }) : t`No chapters`
  const newTip = plural(newChapterCount, { one: '# new chapter to read', other: '# new chapters to read' })
  const savedTip = t`Saved on this device`
  const countTip = nothingWanted
    ? plural(total, {
        one: '# chapter listed, none wanted, nothing will download',
        other: '# chapters listed, none wanted, nothing will download',
      })
    : total === 0 ? t`No source has listed this series' chapters yet, so there is no total to count against.` : undefined
  const downloading = series.downloadingCount > 0
  const downloadTip = downloading && download ? renderLabel(download.label) : null
  const showsReadRing = !readsOnBar && readPct !== null && readPct > 0
  const readThrough = showsReadRing && unread === 0
  const readTotal = total - (have - readable)
  const readOfTotal = readsOnBar && readTotal > 0 ? Math.min(100, (read / readTotal) * 100) : 0
  const readTip = readThrough ? t`All downloaded chapters read` : t`${readChapterCount} of ${have} downloaded read`
  const notMonitoredTip = t`Not monitored`
  const mutedTip = t`Notifications muted`
  const statusOnly = series.monitored ? statusLabel : t`${statusLabel}, not monitored`
  const statusTip = showsReadRing ? t`${statusOnly}. ${readTip}` : statusOnly
  const barTip = total === 0 ? undefined : read !== null ? t`${have} of ${total} downloaded, ${read} read` : t`${have} of ${total} downloaded`
  const bar = (
    <div className="cover-bar-hit" data-tip={barTip}>
      <div className="cover-bar" data-empty={total === 0 || undefined} data-reading={readsOnBar || undefined} data-finished={readOfTotal >= 100 || undefined}>
        <div className="cover-bar-fill" data-complete={complete || undefined} style={{ width: `${pct}%` }} />
        {readOfTotal > 0 && <div className="cover-bar-read" style={{ width: `${readOfTotal}%` }} />}
      </div>
    </div>
  )
  const card = (
    <Link
      to={`/series/${series.id}`} className="cover-card"
      style={series.coverAccent ? ({ '--series-accent': series.coverAccent } as React.CSSProperties) : undefined} data-series-id={series.id}
      data-selected={selected || undefined} data-offline={offline} role={selectMode ? 'checkbox' : undefined} aria-checked={selectMode ? selected : undefined}
      onClick={(e) => {
        if (selectMode) { e.preventDefault(); onToggle(series.id, e.shiftKey) }
      }}
      onKeyDown={(e) => {
        if (selectMode && e.key === ' ') { e.preventDefault(); onToggle(series.id) }
      }}
    >
      <div className="cover-poster">
        {series.coverUrl ? (
          <img
            {...coverReveal} src={series.coverUrl} srcSet={coverSrcSet(series.coverUrl)} sizes={COVER_CARD_SIZES} alt=""
            loading={eager || coverSeen ? 'eager' : 'lazy'} fetchPriority={eager ? 'high' : undefined} decoding={coverSeen ? 'sync' : 'async'}
          />
        ) : (<div className="cover-placeholder" aria-hidden>{series.displayTitle}</div>)}
        <div className="cover-scrim" />
        <span className="cover-check" data-visible={selectMode || undefined} data-checked={selected || undefined} aria-hidden />
        <div className="cover-meta">
          <span className="cover-title" title={series.title}> {series.displayTitle} </span>
          <div className="cover-row">
            {offline === 'unavailable' ? (<span>{t`Not available offline`}</span>) : (<span data-nothing-wanted={nothingWanted || undefined} data-tip={countTip}> {countLabel} </span>)}
            {showsNew && (<span className="cover-new" data-tip={newTip}>{plural(newChapterCount, { one: '# new', other: '# new' })}</span>)}
          </div>
          {bar}
        </div>
        <div className="cover-corners">
          <div className="cover-corner cover-corner-left">
            {offline === 'saved' && (<span className="cover-state" data-tone="saved" data-tip={savedTip} role="img" aria-label={savedTip}><IconDeviceMobileCheck size={13} /></span>)}
            {downloadTip && (<span className="cover-state" data-tone="info" data-tip={downloadTip} role="img" aria-label={downloadTip}><IconDownload size={13} /></span>)}
          </div>
          <div className="cover-corner cover-corner-right">
            {!series.monitored && (
              <span className="cover-badge cover-badge-circle" data-mark="unmonitored" data-tip={notMonitoredTip} role="img" aria-label={notMonitoredTip}><IconEyeOff size={16} /></span>
            )}
            {series.notificationMode === 'Muted' && (
              <span className="cover-badge cover-badge-circle" data-dim data-tip={mutedTip} role="img" aria-label={mutedTip}><IconBellOff size={16} /></span>
            )}
            <span
              className="cover-state" data-tone="status" data-unmonitored={!series.monitored || undefined}
              data-read={readThrough ? 'all' : showsReadRing ? 'part' : undefined} data-tip={statusTip} role="img" aria-label={statusTip}
              style={
                { '--tone': statusColor(status.color), '--tone-on': statusOnColor(status.color), '--ring-pct': showsReadRing ? `${readThrough ? 100 : readPct}%` : undefined } as React.CSSProperties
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
  return <div className="reading-card library-card"> {card} {!selectMode && !offline && <CoverCardMenu series={series} />} </div>
})
