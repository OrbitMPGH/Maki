import { memo, startTransition, useEffect, useState, type CSSProperties } from 'react'
import { useNavigate } from 'react-router-dom'
import {
  IconAffiliate, IconBookmark, IconBookmarkFilled, IconCheck, IconFeather, IconHeartFilled, IconPlus, IconIntersect, IconStarFilled,
  IconUsers,
} from '../../lib/icons'
import type { Icon } from '../../lib/icons'
import { useLibraryCoverLookup, type RecommendationItem } from '../../api/hooks'
import { formatFixedDecimal } from '../../format'
import { Rail } from './Rail'
import { ScoreInline } from './ScoreInline'
import { LightBadge } from '../series/lightMantine'
import { seriesStatusGlyph, seriesStatusVisual, statusColor, statusOnColor } from './status'
import { recommendationCoverProps, smallCoverUrl } from '../../lib/coverSrcSet'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'
import { useLabel } from '../../i18n-context'
import type { ShortlistSource } from '../../api/shortlist'
import { useShortlistToggle } from '../discover/shortlistActions'
import { useSeenCard } from '../../api/discoverWeekly'
import { t as now } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { Thumb } from './Thumb'
import { TagChip } from './TagChip'

export function relationPhrase(kind: string, relatedTo: string): string {
  switch (kind) {
    case 'Sequel':
      return now`Sequel to ${relatedTo}`
    case 'Prequel':
      return now`Prequel to ${relatedTo}`
    case 'Spin-off':
      return now`Spin-off of ${relatedTo}`
    case 'Side story':
      return now`Side story of ${relatedTo}`
    case 'Main story':
      return now`Main story of ${relatedTo}`
    default:
      return now`Related to ${relatedTo}`
  }
}

export function coReadPhrase(item: RecommendationItem): string {
  const finished = item.coReadWithTitle
  return finished ? now`Readers who finished ${finished} also finished this` : now`Readers like you also finished this`
}

function reasonFor(item: RecommendationItem): string {
  if (item.relationKind) { return relationPhrase(item.relationKind, item.relatedToTitle ?? '') }
  const parts: string[] = []
  if (item.authorMatch) parts.push(now`same author`)
  const because = [...item.matchedGenres, ...item.matchedTags].slice(0, 3)
  if (because.length > 0) parts.push(because.join(', '))
  if (item.becauseOfTitle) {
    const { becauseOfTitle } = item
    const feel = now`Feels like ${becauseOfTitle}`
    const feelReasons = parts.join(', ')
    return parts.length > 0 ? now`${feel}, ${feelReasons}` : feel
  }
  if (parts.length > 0) { const reasonList = parts.join(', '); return now`Because: ${reasonList}` }
  return now`Similar feel`
}

function posterUrl(item: RecommendationItem): string | null { return smallCoverUrl(item.thumbUrl ?? item.thumbUrlHiDpi ?? item.coverUrl) ?? null }

function RatingChip({ rating }: { rating: number }) {
  return <span className="cover-badge discover-rating"><IconStarFilled size={12} style={{ color: 'var(--rating)' }} />{formatFixedDecimal(rating / 10, 1)}</span>
}
export type OpenItem = (item: RecommendationItem, source?: ShortlistSource) => void

function openWith(onOpen: OpenItem, item: RecommendationItem, savedFrom?: ShortlistSource) {
  if (savedFrom) onOpen(item, savedFrom)
  else onOpen(item)
}

function cardLabel(title: string, owned: boolean, saved: boolean): string {
  if (owned) return now`View ${title}`
  return saved ? now`View ${title}, on your shortlist` : now`View and add ${title}`
}

function CardSaveButton({ title, saved, onToggle }: { title: string; saved: boolean; onToggle: () => void }) {
  const { t } = useLingui()
  return (
    <button
      type="button" className="discover-card-save" aria-pressed={saved} aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
      data-tip={saved ? t`Remove from shortlist` : t`Shortlist`} onClick={onToggle}
    >
      {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
    </button>
  )
}

function DiscoverSub({ item }: { item: RecommendationItem }) {
  const label = useLabel()
  const { year, status, totalChapters } = item
  const visual = seriesStatusVisual(status)
  const Glyph = seriesStatusGlyph(status)
  return (
    <div className="discover-sub">
      <span className="discover-sub-status">
        <span className="discover-sub-state">
          <span className="discover-sub-disc" style={{ '--tone': statusColor(visual.color), '--tone-on': statusOnColor(visual.color) } as CSSProperties} aria-hidden>
            <Glyph size={10} />
          </span>
          <span className="discover-sub-word">{label(visual.label)}</span>
        </span>
        {year ? <span className="discover-sub-year">{year}</span> : null}
      </span>
      {totalChapters ? (<span className="discover-sub-chapters"><Trans>{totalChapters} ch.</Trans></span>) : null}
    </div>
  )
}
export const RecommendationCard = memo(function RecommendationCard({ item, inLibrarySeriesId, onOpen, reasonOverride, savedFrom, trackSeen = true }:  {
  item: RecommendationItem; inLibrarySeriesId: number | null; onOpen: OpenItem; reasonOverride?: string | null; savedFrom?: ShortlistSource;
  trackSeen?: boolean;
}) {
  const { t } = useLingui()
  const owned = inLibrarySeriesId != null
  const reason = reasonOverride !== undefined ? reasonOverride : reasonFor(item)
  const { title } = item
  const { saved, usable, toggle } = useShortlistToggle(item.providerId, title, savedFrom)
  const seenRef = useSeenCard<HTMLDivElement>(item.providerId, trackSeen && !owned)
  return (
    <div ref={seenRef} className="cover-card discover-card">
      <button type="button" className="discover-card-action" aria-label={cardLabel(title, owned, saved)} onClick={() => openWith(onOpen, item, savedFrom)} />
      {!owned && usable && <CardSaveButton title={title} saved={saved} onToggle={toggle} />}
      <div className="cover-poster" data-series-cover={inLibrarySeriesId ?? undefined} style={thumbHashStyle(item.thumbHash)}>
        {(() => {
          const coverProps = recommendationCoverProps(item)
          return coverProps ? (<img {...coverProps} {...fadeInImage} alt="" loading="lazy" decoding="async" />) : (<div className="cover-placeholder" aria-hidden>{item.title}</div>)
        })()}
        <div className="cover-scrim" />
        {item.rating != null && <RatingChip rating={item.rating} />}
        {owned ? (<span className="discover-corner" data-owned="true" data-tip={t`In library`} aria-hidden="true"><IconCheck size={16} /></span>) : saved ? (
          <span className="discover-corner" data-saved="true" data-tip={t`On your shortlist`} aria-hidden="true"><IconBookmarkFilled size={16} /></span>
        ) : (<span className="discover-corner" data-add="true" data-tip={t`View and add`} aria-hidden="true"><IconPlus size={16} /></span>)}
        <div className="discover-meta">
          {reason && (<span className="discover-reason" title={reason}> {reason} </span>)}
          <span className="cover-title" title={item.title}> {item.title} </span>
          <DiscoverSub item={item} />
        </div>
      </div>
    </div>
  )
})
export const RecommendationRow = memo(function RecommendationRow({ item, inLibrarySeriesId, density, onOpen, reasonOverride, savedFrom }:  {
  item: RecommendationItem; inLibrarySeriesId: number | null; density: 'compact' | 'default' | 'comfortable'; onOpen: OpenItem;
  reasonOverride?: string | null; savedFrom?: ShortlistSource;
}) {
  const navigate = useNavigate()
  const { t } = useLingui()
  const label = useLabel()
  const owned = inLibrarySeriesId != null
  const reason = reasonOverride !== undefined ? reasonOverride : reasonFor(item)
  const status = seriesStatusVisual(item.status)
  const thumbSize = density === 'compact' ? 48 : density === 'comfortable' ? 72 : 56
  const { totalChapters, title } = item
  const { saved, usable, toggle } = useShortlistToggle(item.providerId, title, savedFrom)
  return (
    <div className={`series-row discover-row ${density}`}>
      <button
        type="button" className="discover-row-action" aria-label={cardLabel(title, owned, saved)}
        onClick={() => (owned ? navigate(`/series/${inLibrarySeriesId}`) : openWith(onOpen, item, savedFrom))}
      />
      <Thumb className="row-cover" src={posterUrl(item)} thumbHash={item.thumbHash} size="lg" width={thumbSize} data-series-cover={inLibrarySeriesId ?? undefined} />
      <div className="row-body">
        <div className="row-header">
          <span className="row-title series-title" data-lines="1" title={item.title}> {item.title} </span>
          {item.year && <span className="row-year">{item.year}</span>}
          <LightBadge color={statusColor(status.color)} leftSection={<status.Icon size={12} />}> {label(status.label)} </LightBadge>
          {owned && (<span className="cover-badge cover-badge-circle" data-tip={t`In library`} style={{ flexShrink: 0 }}><IconCheck size={12} /></span>)}
        </div>
        {reason && <div className="row-description">{reason}</div>}
        <div className="row-progress">
          {item.rating != null && (<ScoreInline score={item.rating} />)}
          {totalChapters != null && (<span className="cover-count tnum"><Trans>{totalChapters} ch.</Trans></span>)}
        </div>
      </div>
      {!owned && usable && (
        <button
          type="button" className="row-shortlist" aria-pressed={saved} aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
          data-tip={saved ? t`Remove from shortlist` : t`Shortlist`} onClick={toggle}
        >
          {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
        </button>
      )}
    </div>
  )
})

function relationLabel(kind: string): string {
  switch (kind) {
    case 'Sequel':
      return now`Sequel to`
    case 'Prequel':
      return now`Prequel to`
    case 'Spin-off':
      return now`Spin-off of`
    case 'Side story':
      return now`Side story of`
    case 'Main story':
      return now`Main story of`
    default:
      return now`Related to`
  }
}
export type EngineWhy =   {
  Glyph: Icon; text: string; seed?: { label: string; title: string; id: string | null; thumb: string | null }; rail?: string; brief?: string;
}

function engineWhy(item: RecommendationItem): EngineWhy {
  if (item.relationKind && item.relatedToTitle) {
    return {
      Glyph: IconAffiliate, text: relationPhrase(item.relationKind, item.relatedToTitle), rail: relationPhrase(item.relationKind, item.relatedToTitle),
      seed: { label: relationLabel(item.relationKind), title: item.relatedToTitle, id: item.relatedToId ?? null, thumb: item.relatedToThumbUrl ?? null },
    }
  }
  if (item.becauseOfTitle) {
    const { becauseOfTitle } = item
    return {
      Glyph: IconIntersect, text: now`Feels like ${becauseOfTitle}`, rail: now`These feel like ${becauseOfTitle}`,
      seed: { label: now`Feels like`, title: becauseOfTitle, id: item.becauseOfId ?? null, thumb: item.becauseOfThumbUrl ?? null, },
    }
  }
  if (item.authorMatch) { return { Glyph: IconFeather, text: now`By an author you read` } }
  if (item.coRead && item.coReadWithTitle) {
    const finished = item.coReadWithTitle
    return {
      Glyph: IconUsers, text: coReadPhrase(item), rail: now`Readers who finished ${finished} also finished these`,
      seed: { label: now`Fans of`, title: item.coReadWithTitle, id: item.coReadWithId ?? null, thumb: item.coReadWithThumbUrl ?? null, },
    }
  }
  if (item.coRead) { return { Glyph: IconUsers, text: coReadPhrase(item), brief: now`Similar readers finished it`, } }
  if (item.coRecommended) { return { Glyph: IconUsers, text: now`Readers like you also recommended this`, brief: now`Similar readers recommend it`, } }
  if (item.tasteMatch) return { Glyph: IconHeartFilled, text: now`Close to your taste` }
  return { Glyph: IconIntersect, text: now`Similar feel` }
}

export function engineReason(item: RecommendationItem): Pick<EngineWhy, 'Glyph' | 'text'> | null {
  const known = (item.relationKind && item.relatedToTitle) || item.becauseOfTitle || item.authorMatch || item.coRead || item.coRecommended || item.tasteMatch
  return known ? engineWhy(item) : null
}

function sharedWhy(items: RecommendationItem[]): EngineWhy | null {
  if (items.length < 2) return null
  const key = (why: EngineWhy) => (why.seed && why.rail ? `${why.seed.label}|${why.seed.id ?? why.seed.title}` : null)
  const first = engineWhy(items[0])
  const firstKey = key(first)
  if (firstKey == null) return null
  return items.every((item) => key(engineWhy(item)) === firstKey) ? first : null
}

export function useSeedCover() {
  const coverFor = useLibraryCoverLookup()
  return (item: RecommendationItem) => { const seed = engineWhy(item).seed; return seed ? coverFor(seed.id) ?? seed.thumb : null }
}
export const EngineCard = memo(function EngineCard({ item, inLibrarySeriesId, onOpen, seedCoverUrl, savedFrom, reasonInRail = false, why }:  {
  item: RecommendationItem; inLibrarySeriesId: number | null; onOpen: OpenItem; seedCoverUrl?: string | null; savedFrom?: ShortlistSource;
  reasonInRail?: boolean; why?: Pick<EngineWhy, 'Glyph' | 'text'>;
}) {
  const { t } = useLingui()
  const owned = inLibrarySeriesId != null
  const resolved: EngineWhy = why ?? engineWhy(item)
  const { Glyph, text, seed, brief } = resolved
  const shown = brief ?? text
  const { title } = item
  const { saved, usable, toggle } = useShortlistToggle(item.providerId, title, savedFrom)
  const chips = [...item.matchedTags, ...item.matchedGenres].slice(0, 3)
  const seenRef = useSeenCard<HTMLDivElement>(item.providerId, !owned)
  return (
    <div ref={seenRef} className="cover-card discover-card engine-card">
      <button type="button" className="discover-card-action" aria-label={cardLabel(title, owned, saved)} onClick={() => openWith(onOpen, item, savedFrom)} />
      {!owned && usable && <CardSaveButton title={title} saved={saved} onToggle={toggle} />}
      <div className="cover-poster" data-series-cover={inLibrarySeriesId ?? undefined} style={thumbHashStyle(item.thumbHash)}>
        {(() => {
          const coverProps = recommendationCoverProps(item)
          return coverProps ? (<img {...coverProps} {...fadeInImage} alt="" loading="lazy" decoding="async" />) : (<div className="cover-placeholder" aria-hidden>{item.title}</div>)
        })()}
        <div className="cover-scrim" />
        {item.rating != null && <RatingChip rating={item.rating} />}
        {owned ? (<span className="discover-corner" data-owned="true" data-tip={t`In library`} aria-hidden="true"><IconCheck size={16} /></span>) : saved ? (
          <span className="discover-corner" data-saved="true" data-tip={t`On your shortlist`} aria-hidden="true"><IconBookmarkFilled size={16} /></span>
        ) : (<span className="discover-corner" data-add="true" data-tip={t`View and add`} aria-hidden="true"><IconPlus size={16} /></span>)}
        <div className="discover-meta"> <span className="cover-title" title={item.title}> {item.title} </span> <DiscoverSub item={item} /> </div>
      </div>
      {reasonInRail ? (
        <div className="engine-why">{chips.length > 0 && (<span className="engine-why-chips"> {chips.map((c) => (<TagChip key={c} size="sm" title={c}> {c} </TagChip>))} </span>)}</div>
      ) : (
        <div className="engine-why">
          {seed ? (
            <span className="engine-why-seed-row" title={text}>
              {seedCoverUrl && (<img {...fadeInImage} className="engine-why-seed" src={smallCoverUrl(seedCoverUrl)} alt="" loading="lazy" decoding="async" />)}
              <span className="engine-why-seed-body">
                <span className="engine-why-kind"> <Glyph size={12} /> <span>{seed.label}</span> </span>
                <span className="engine-why-seed-title">{seed.title}</span>
              </span>
            </span>
          ) : (<span className="engine-why-line" title={text}> <Glyph size={13} /> <span className="engine-why-text">{shown}</span> </span>)}
          {!seed && chips.length > 0 && (<span className="engine-why-chips"> {chips.map((c) => (<TagChip key={c} size="sm" title={c}> {c} </TagChip>))} </span>)}
        </div>
      )}
    </div>
  )
})
const INITIAL_RAIL_CARDS = 10

function useProgressiveItems<T>(items: T[]): T[] {
  const [expanded, setExpanded] = useState(items.length <= INITIAL_RAIL_CARDS)
  useEffect(() => {
    if (expanded || items.length <= INITIAL_RAIL_CARDS) return
    const id = requestAnimationFrame(() => { startTransition(() => setExpanded(true)) })
    return () => cancelAnimationFrame(id)
  }, [expanded, items.length])
  return expanded || items.length <= INITIAL_RAIL_CARDS ? items : items.slice(0, INITIAL_RAIL_CARDS)
}

export function EngineRailRow({ items, seriesIdFor, onOpen, savedFrom }:  { items: RecommendationItem[]; seriesIdFor: (item: RecommendationItem) => number | null; onOpen: OpenItem; savedFrom?: ShortlistSource }) {
  const seedCover = useSeedCover()
  const shared = sharedWhy(items)
  const sharedCover = shared ? seedCover(items[0]) : null
  const SharedGlyph = shared?.Glyph
  const visibleItems = useProgressiveItems(items)
  return (
    <>
      {shared && SharedGlyph && (
        <p className="engine-rail-reason">
          {sharedCover && <img {...fadeInImage} src={smallCoverUrl(sharedCover)} alt="" loading="lazy" decoding="async" />}
          <SharedGlyph size={13} />
          <span className="engine-rail-reason-text" title={shared.rail}>{shared.rail}</span>
        </p>
      )}
      <Rail engine>
        {visibleItems.map((item) => (
          <div key={item.providerId} className="discover-rail-item">
            <EngineCard item={item} inLibrarySeriesId={seriesIdFor(item)} onOpen={onOpen} seedCoverUrl={seedCover(item)} savedFrom={savedFrom} reasonInRail={shared != null} />
          </div>
        ))}
      </Rail>
    </>
  )
}

export function DiscoverRailRow({ items, seriesIdFor, onOpen, showReason = false, savedFrom, reasonOf }:  {
  items: RecommendationItem[]; seriesIdFor: (item: RecommendationItem) => number | null; onOpen: OpenItem; savedFrom?: ShortlistSource;
  showReason?: boolean; reasonOf?: (item: RecommendationItem) => string | null;
}) {
  const visibleItems = useProgressiveItems(items)
  return (
    <Rail>
      {visibleItems.map((item) => (
        <div key={item.providerId} className="discover-rail-item">
          <RecommendationCard
            item={item} inLibrarySeriesId={seriesIdFor(item)} onOpen={onOpen} reasonOverride={reasonOf ? reasonOf(item) : showReason ? undefined : null} savedFrom={savedFrom}
          />
        </div>
      ))}
    </Rail>
  )
}
