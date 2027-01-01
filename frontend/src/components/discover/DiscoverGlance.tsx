import type { Ref } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconInfoCircle } from '../../lib/icons'
import { altTitleLabel, readableTitles } from '../../api/titles'
import { CONTENT_RATING_LABELS, type MangaBakaDetail } from '../../api/hooks'
import { TYPE_LABELS } from '../CatalogueFilters'
import { useLabel } from '../../i18n-context'
import { Creators, DetailRecord } from './DiscoverRecord'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'

/**
 * The facts about a series that are read rather than scanned: who made it, who prints it, and the
 * publication numbers the band doesn't carry.
 */
export function DiscoverGlance({
  ref,
  detail,
  onNavigate,
}: {
  ref?: Ref<HTMLDivElement>
  detail: MangaBakaDetail
  /** Closes the modal before a creator link navigates out from under it. */
  onNavigate: () => void
}) {
  const { t, i18n } = useLingui()
  const renderLabel = useLabel()
  const { year, status } = detail
  const altTitles = readableTitles(detail.altTitles, i18n.locale).filter(
    (a) => a.title !== detail.nativeTitle && a.title !== detail.romanizedTitle,
  )
  const ongoing = year != null && status === 'Ongoing'
  const hasCredits =
    detail.authors.length > 0 || detail.artists.length > 0 || detail.publishers.length > 0 || !!detail.type
  const hasNumbers =
    year != null || detail.totalChapters != null || detail.finalVolume != null || !!detail.contentRating
  const hasTitles = !!detail.nativeTitle || !!detail.romanizedTitle || altTitles.length > 0
  // A sparse record would leave the title over an empty list.
  if (!hasCredits && !hasNumbers && !hasTitles) return null

  return (
    <Panel ref={ref} className="glance-panel">
      <PanelTitle order={2} icon={IconInfoCircle}>
        <Trans>At a glance</Trans>
      </PanelTitle>

      <div className="glance-groups">
        {hasCredits && (
          <dl className="detail-records">
            {detail.authors.length > 0 && (
              <DetailRecord label={t`Story`}>
                <Creators values={detail.authors} role="author" onNavigate={onNavigate} />
              </DetailRecord>
            )}
            {detail.artists.length > 0 && (
              <DetailRecord label={t`Art`}>
                <Creators values={detail.artists} role="artist" onNavigate={onNavigate} />
              </DetailRecord>
            )}
            {detail.publishers.length > 0 && (
              <DetailRecord label={t`Publishers`}>
                <Creators values={detail.publishers} role="studio" onNavigate={onNavigate} />
              </DetailRecord>
            )}
            {/* The wire value picks the label; an unknown one falls through as itself rather than
                as nothing, which is what `useLabel` does with a plain string. */}
            {detail.type && (
              <DetailRecord label={t`Type`}>{renderLabel(TYPE_LABELS[detail.type] ?? detail.type)}</DetailRecord>
            )}
          </dl>
        )}
        {hasNumbers && (
          <dl className="detail-records">
            {year != null && (
              <DetailRecord label={t`Published`}>
                <span>{ongoing ? <Trans>{year} – present</Trans> : year}</span>
              </DetailRecord>
            )}
            {detail.totalChapters != null && (
              <DetailRecord label={t`Chapters`}>
                <span>{detail.totalChapters}</span>
              </DetailRecord>
            )}
            {detail.finalVolume != null && (
              <DetailRecord label={t`Volumes`}>
                <span>{detail.finalVolume}</span>
              </DetailRecord>
            )}
            {detail.contentRating && (
              <DetailRecord label={t`Content rating`}>
                {renderLabel(CONTENT_RATING_LABELS[detail.contentRating] ?? detail.contentRating)}
              </DetailRecord>
            )}
          </dl>
        )}
        {hasTitles && (
          <dl className="detail-records glance-titles">
            {detail.nativeTitle && (
              <DetailRecord label={t`Original title`}>{detail.nativeTitle}</DetailRecord>
            )}
            {detail.romanizedTitle && <DetailRecord label={t`Romanized title`}>{detail.romanizedTitle}</DetailRecord>}
            {altTitles.length > 0 && (
              <DetailRecord label={t`Also known as`}>
                {altTitles.map((a, i) => (
                  <span key={i}>
                    {i > 0 && ', '}
                    <span lang={a.language ?? undefined}>{a.title}</span>
                    {altTitleLabel(a).slice(a.title.length)}
                  </span>
                ))}
              </DetailRecord>
            )}
          </dl>
        )}
      </div>
    </Panel>
  )
}
