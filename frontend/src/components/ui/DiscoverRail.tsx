import { memo, startTransition, useEffect, useState, type CSSProperties, type ReactNode } from 'react'
import { useNavigate } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import {
  IconAffiliate,
  IconBookmark,
  IconBookmarkFilled,
  IconCheck,
  IconDownload,
  IconFeather,
  IconHeartFilled,
  IconIntersect,
  IconStarFilled,
  IconTag,
  IconThumbDown,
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
import { useFollowedAdd } from '../../lib/followedAdds'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'
import { useLabel } from '../../i18n-context'
import type { ShortlistSource } from '../../api/shortlist'
import { cardPress, passFromCard, warmNotForMe, type CardTitle } from '../discover/cardPress'
import { useShortlistToggle } from '../discover/shortlistActions'
import { useLeads } from '../discover/useLeads'
import { useSeenCard } from '../../api/discoverWeekly'
import { t as now } from '@lingui/core/macro'
import { useLingui as useLanguage } from '@lingui/react'
import { Trans, useLingui } from '@lingui/react/macro'
import { Thumb } from './Thumb'
import { TagChip } from './TagChip'

/**
 * Poster cards for catalogue (MangaBaka) items, and the horizontal rail that lays them out.
 *
 * Lives here rather than in DiscoverPage because three surfaces render these (Discover, the
 * series page's related rail and the Home dashboard) and importing them from a page module
 * dragged that page's filter panel and its Mantine sliders into every consumer's bundle.
 *
 * For *owned* series use `components/ui/CoverCard` instead; these take a catalogue item, which
 * has no library id, no download counts and no read progress.
 */

/**
 * "Sequel to X" and friends. `kind` is the server's wire value; each gets its own whole sentence
 * because the preposition belongs to the kind, and in most languages so does the word order.
 */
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
      // An unknown wire value is not interpolated: it is English and would stay English.
      return now`Related to ${relatedTo}`
  }
}

/** The co-read reason, naming the reader's own title the crowd finished alongside this one when known. */
export function coReadPhrase(item: RecommendationItem): string {
  const finished = item.coReadWithTitle
  return finished
    ? now`Readers who finished ${finished} also finished this`
    : now`Readers like you also finished this`
}

function reasonFor(item: RecommendationItem): string {
  if (item.relationKind) {
    return relationPhrase(item.relationKind, item.relatedToTitle ?? '')
  }
  const parts: string[] = []
  if (item.authorMatch) parts.push(now`same author`)
  const because = [...item.matchedGenres, ...item.matchedTags].slice(0, 3)
  if (because.length > 0) parts.push(because.join(', '))
  // Semantic picks name the seed whose feel drove them; genre-only hits keep "Because:".
  if (item.becauseOfTitle) {
    const { becauseOfTitle } = item
    const feel = now`Feels like ${becauseOfTitle}`
    const feelReasons = parts.join(', ')
    return parts.length > 0 ? now`${feel}, ${feelReasons}` : feel
  }
  if (parts.length > 0) {
    const reasonList = parts.join(', ')
    return now`Because: ${reasonList}`
  }
  return now`Similar feel`
}

function posterUrl(item: RecommendationItem): string | null {
  return smallCoverUrl(item.thumbUrl ?? item.thumbUrlHiDpi ?? item.coverUrl) ?? null
}

function RatingChip({ rating }: { rating: number }) {
  return (
    <span className="cover-badge discover-rating">
      <IconStarFilled size={12} style={{ color: 'var(--rating)' }} />
      {formatFixedDecimal(rating / 10, 1)}
    </span>
  )
}

/** The opener learns where a card sits alongside the item, so the modal saves it with the right provenance. */
export type OpenItem = (item: RecommendationItem, source?: ShortlistSource) => void

function openWith(onOpen: OpenItem, item: RecommendationItem, savedFrom?: ShortlistSource) {
  if (savedFrom) onOpen(item, savedFrom)
  else onOpen(item)
}

function cardLabel(title: string, owned: boolean, saved: boolean, onItsWay: boolean): string {
  if (onItsWay) return now`View ${title}, on its way`
  if (owned) return now`View ${title}`
  return saved ? now`View ${title}, on your shortlist` : now`View and add ${title}`
}

/**
 * What can be done with a title from its cover: pass on it, then save it. Real buttons that come after
 * `.discover-card-action` in the DOM, so they are the card's next keyboard stops, and stack above that
 * overlay with `z-index`. With a mouse they show under hover or focus. A touch screen always shows Save,
 * and passes from the menu of a long press.
 */
function CardTools({
  title,
  saved,
  onSave,
  onPass,
}: {
  title: string
  saved: boolean
  onSave: () => void
  onPass?: () => void
}) {
  return (
    <div className="discover-card-tools">
      {onPass && (
        <button
          type="button"
          className="discover-card-tool"
          data-pass
          // Reflow hands the focus on to the next card's, so one title after another can be passed with the keyboard.
          data-reflow-focus
          aria-label={now`Not for me: ${title}`}
          data-tip={`${now`Not for me`}\n${now`Hides it and shows fewer like it`}`}
          onPointerEnter={warmNotForMe}
          onFocus={warmNotForMe}
          onClick={onPass}
        >
          <IconThumbDown size={16} />
        </button>
      )}
      <button
        type="button"
        className="discover-card-tool"
        aria-pressed={saved}
        aria-label={saved ? now`Remove ${title} from your shortlist` : now`Shortlist ${title}`}
        data-tip={saved ? now`Remove from shortlist` : now`Shortlist`}
        onClick={onSave}
      >
        {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
      </button>
    </div>
  )
}

/** Added during this visit, and nothing can be read yet. */
export function useOnItsWay(providerId: string): boolean {
  const mark = useFollowedAdd(providerId)
  return mark === 'adding' || mark === 'onItsWay'
}

/** A fact about the title, in the corner where the buttons come up. */
function cardMark(owned: boolean, onItsWay: boolean, saved: boolean) {
  const mark = (tip: string, Glyph: Icon, kind?: 'coming' | 'saved') => (
    <span className="discover-corner" data-kind={kind} data-tip={tip} aria-hidden="true">
      <Glyph size={16} />
    </span>
  )
  if (onItsWay) return mark(now`On its way`, IconDownload, 'coming')
  if (owned) return mark(now`In library`, IconCheck)
  return saved ? mark(now`On your shortlist`, IconBookmarkFilled, 'saved') : null
}

/** Status disc and word, then the year, on the left; "103 ch." on the right. The year drops out
 *  first on a narrow card, so the status always survives. */
function DiscoverSub({ item }: { item: RecommendationItem }) {
  const label = useLabel()
  const { year, status, totalChapters } = item
  const visual = seriesStatusVisual(status)
  const Glyph = seriesStatusGlyph(status)
  return (
    <div className="discover-sub">
      <span className="discover-sub-status">
        <span className="discover-sub-state">
          <span
            className="discover-sub-disc"
            style={{ '--tone': statusColor(visual.color), '--tone-on': statusOnColor(visual.color) } as CSSProperties}
            aria-hidden
          >
            <Glyph size={10} />
          </span>
          <span className="discover-sub-word">{label(visual.label)}</span>
        </span>
        {year ? <span className="discover-sub-year">{year}</span> : null}
      </span>
      {totalChapters ? (
        <span className="discover-sub-chapters">
          <Trans>{totalChapters} ch.</Trans>
        </span>
      ) : null}
    </div>
  )
}

interface CardProps {
  item: RecommendationItem
  /** Library series id if already owned (shows a persistent "in library" check); null otherwise. */
  inLibrarySeriesId: number | null
  onOpen: OpenItem
  /** Where this card is shown, kept with the title when it is shortlisted. Keep it referentially stable. */
  savedFrom?: ShortlistSource
  /** For results the reader asked for (search, a creator): they can be saved, but "Not for me" answers a suggestion. */
  saveOnly?: boolean
  /** The card is itself the item of its grid, so `Reflow` moves it. In a rail the element around it is. */
  reflow?: boolean
}

/**
 * The poster both kinds of card share: cover art as the hero, title and meta on a scrim, the score, and
 * the marks and buttons in the corner.
 *
 * Built from plain elements + CSS classes rather than Mantine's Badge/Tooltip/ActionIcon/Text, for the
 * same reason `CoverCard` is (see the note there): each Mantine component resolves its styles API per
 * instance and each Tooltip mounts a floating-ui instance, and the Discover tab puts 240 of these on the
 * page at once. Measured on that tab: 561 ms and a 138 ms long task to mount them the Mantine way.
 * Tooltips come from the app-wide delegated `TipLayer` via `data-tip`.
 */
function CatalogueCard({
  item,
  inLibrarySeriesId,
  onOpen,
  savedFrom,
  saveOnly = false,
  reflow = false,
  trackSeen = true,
  className = 'cover-card discover-card',
  reason,
  children,
}: CardProps & {
  /** Records the card as seen once it has been on screen (see `useSeenCard`). Off for Discover Weekly's own picks. */
  trackSeen?: boolean
  className?: string
  /** A line above the title. */
  reason?: string | null
  /** Stands under the poster. */
  children?: ReactNode
}) {
  // The labels here are plain text, so a change of language has to draw the card again.
  useLanguage()
  const client = useQueryClient()
  const owned = inLibrarySeriesId != null
  const { title, providerId } = item
  const cover = posterUrl(item)
  const onItsWay = useOnItsWay(providerId)
  const { saved, usable, toggle } = useShortlistToggle(providerId, title, savedFrom, cover)
  const seenRef = useSeenCard<HTMLDivElement>(providerId, trackSeen && !owned)
  const offered = !owned && !onItsWay && usable
  const passable = offered && !saveOnly
  const card: CardTitle = { providerId, title, cover, savedFrom }
  const coverProps = recommendationCoverProps(item)

  return (
    <div
      ref={seenRef}
      className={className}
      data-reflow={reflow ? `title:${providerId}` : undefined}
      {...(passable && cardPress(card))}
    >
      {/* One native control owns the poster. The buttons after it are its siblings, so a title you
          don't have is up to three keyboard stops: open, pass, save. */}
      <button
        type="button"
        className="discover-card-action"
        aria-label={cardLabel(title, owned, saved, onItsWay)}
        onClick={() => openWith(onOpen, item, savedFrom)}
      />
      {offered && (
        <CardTools title={title} saved={saved} onSave={toggle} onPass={passable ? () => passFromCard(client, card) : undefined} />
      )}
      <div
        className="cover-poster"
        data-series-cover={inLibrarySeriesId ?? undefined}
        style={thumbHashStyle(item.thumbHash)}
      >
        {coverProps ? (
          <img {...coverProps} {...fadeInImage} alt="" loading="lazy" decoding="async" />
        ) : (
          <div className="cover-placeholder" aria-hidden>{title}</div>
        )}
        <div className="cover-scrim" />

        {item.rating != null && <RatingChip rating={item.rating} />}
        {cardMark(owned, onItsWay, saved)}

        <div className="discover-meta">
          {reason && (
            <span className="discover-reason" title={reason}>
              {reason}
            </span>
          )}
          <span className="cover-title" title={title}>
            {title}
          </span>
          <DiscoverSub item={item} />
        </div>
      </div>
      {children}
    </div>
  )
}

/** Poster-forward Discover card.
 *
 *  Memoized because Discover mounts hundreds of these at once: without it, any state change on
 *  an ancestor (a keystroke in the search box, say) reconciles every card on the page. */
export const RecommendationCard = memo(function RecommendationCard({
  reasonOverride,
  ...card
}: CardProps & {
  /** Overrides the reason line: a string replaces it, `null` hides it. Omit for the default. */
  reasonOverride?: string | null
  trackSeen?: boolean
}) {
  useLanguage()
  return <CatalogueCard {...card} reason={reasonOverride !== undefined ? reasonOverride : reasonFor(card.item)} />
})

/** List-view row for a catalogue item, mirroring `SeriesRow`'s layout/classes so grid/list toggle
 *  reads as the same feature across Library and Discover. Owned items link into the library;
 *  unowned ones open the detail modal instead, same split as the poster card's corner control. */
export const RecommendationRow = memo(function RecommendationRow({
  item,
  inLibrarySeriesId,
  density,
  onOpen,
  reasonOverride,
  savedFrom,
  saveOnly = false,
  reflow = false,
}: {
  item: RecommendationItem
  inLibrarySeriesId: number | null
  density: 'compact' | 'default' | 'comfortable'
  onOpen: OpenItem
  reasonOverride?: string | null
  savedFrom?: ShortlistSource
  /** As on the card. */
  saveOnly?: boolean
  reflow?: boolean
}) {
  const navigate = useNavigate()
  const { t } = useLingui()
  const label = useLabel()
  const owned = inLibrarySeriesId != null
  const reason = reasonOverride !== undefined ? reasonOverride : reasonFor(item)
  const status = seriesStatusVisual(item.status)
  const thumbSize = density === 'compact' ? 48 : density === 'comfortable' ? 72 : 56
  const { totalChapters, title, providerId } = item
  const cover = posterUrl(item)
  const onItsWay = useOnItsWay(providerId)
  const { saved, usable, toggle } = useShortlistToggle(providerId, title, savedFrom, cover)
  const offered = !owned && !onItsWay && usable

  // Same shape as the card: one button covers the row and opens it, and the save button is a
  // sibling stacked above it, so no control sits inside another.
  return (
    <div
      className={`series-row discover-row ${density}`}
      data-reflow={reflow ? `title:${providerId}` : undefined}
      {...(offered && !saveOnly && cardPress({ providerId, title, cover, savedFrom }))}
    >
      <button
        type="button"
        className="discover-row-action"
        aria-label={cardLabel(title, owned, saved, onItsWay)}
        onClick={() => (owned ? navigate(`/series/${inLibrarySeriesId}`) : openWith(onOpen, item, savedFrom))}
      />
      <Thumb
        className="row-cover"
        src={cover}
        thumbHash={item.thumbHash}
        size="lg"
        width={thumbSize}
        data-series-cover={inLibrarySeriesId ?? undefined}
      />

      <div className="row-body">
        <div className="row-header">
          <span className="row-title series-title" data-lines="1" title={item.title}>
            {item.title}
          </span>
          {item.year && <span className="row-year">{item.year}</span>}
          <LightBadge color={statusColor(status.color)} leftSection={<status.Icon size={12} />}>
            {label(status.label)}
          </LightBadge>
          {(owned || onItsWay) && (
            <span
              className="cover-badge cover-badge-circle"
              data-tip={onItsWay ? t`On its way` : t`In library`}
              style={{ flexShrink: 0 }}
            >
              {onItsWay ? <IconDownload size={12} /> : <IconCheck size={12} />}
            </span>
          )}
        </div>

        {reason && <div className="row-description">{reason}</div>}

        <div className="row-progress">
          {item.rating != null && (
            <ScoreInline score={item.rating} />
          )}
          {totalChapters != null && (
            <span className="cover-count">
              <Trans>{totalChapters} ch.</Trans>
            </span>
          )}
        </div>
      </div>

      {offered && (
        <button
          type="button"
          className="row-shortlist"
          aria-pressed={saved}
          aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
          data-tip={saved ? t`Remove from shortlist` : t`Shortlist`}
          onClick={toggle}
        >
          {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
        </button>
      )}
    </div>
  )
})


/* --- Engine rails ---------------------------------------------------------
   A second rail shape, for rows the recommender produced rather than rows the catalogue did.
   "Trending now" is a leaderboard and needs no defence; "Based on your recent activity" is a claim
   about this reader, and a claim you cannot see the grounds for is just a row of covers. So these
   cards are wider, and they carry the grounds under the poster instead of squeezed into the scrim
   where the catalogue card's optional reason line lives. */

/** The relation as a label that sits above the related title rather than around it. */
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

export type EngineWhy = {
  Glyph: Icon
  /** The whole sentence, for the tooltip and for reasons that name no series. */
  text: string
  /** Reasons that name one of the reader's series split into the kind and the series itself. */
  seed?: { label: string; title: string; id: string | null; thumb: string | null }
  /** The same reason said of a whole rail, for when every card in it would carry it. */
  rail?: string
  /** A shorter form for the card's fixed-height footer. Falls back to `text`. */
  brief?: string
  /** What it says as the second line, under the tag that leads. Falls back to `brief`. */
  second?: string
}

/** The strongest thing the engine can say about one pick, and the icon that says which kind it is. */
function engineWhy(item: RecommendationItem): EngineWhy {
  if (item.relationKind && item.relatedToTitle) {
    return {
      Glyph: IconAffiliate,
      text: relationPhrase(item.relationKind, item.relatedToTitle),
      rail: relationPhrase(item.relationKind, item.relatedToTitle),
      seed: {
        label: relationLabel(item.relationKind),
        title: item.relatedToTitle,
        id: item.relatedToId ?? null,
        thumb: item.relatedToThumbUrl ?? null,
      },
    }
  }
  if (item.becauseOfTitle) {
    const { becauseOfTitle } = item
    return {
      Glyph: IconIntersect,
      text: now`Feels like ${becauseOfTitle}`,
      rail: now`These feel like ${becauseOfTitle}`,
      seed: {
        label: now`Feels like`,
        title: becauseOfTitle,
        id: item.becauseOfId ?? null,
        thumb: item.becauseOfThumbUrl ?? null,
      },
    }
  }
  if (item.authorMatch) {
    return { Glyph: IconFeather, text: now`By an author you read` }
  }
  // The crowd signals come after the item-specific ones on purpose: on the cohort rail every pick
  // has `coRead`, and a card repeating its own heading twenty times says nothing.
  if (item.coRead && item.coReadWithTitle) {
    const finished = item.coReadWithTitle
    return {
      Glyph: IconUsers,
      text: coReadPhrase(item),
      rail: now`Readers who finished ${finished} also finished these`,
      seed: {
        label: now`Fans of`,
        title: item.coReadWithTitle,
        id: item.coReadWithId ?? null,
        thumb: item.coReadWithThumbUrl ?? null,
      },
    }
  }
  if (item.coRead) {
    return {
      Glyph: IconUsers,
      text: coReadPhrase(item),
      brief: now`Similar readers finished it`,
    }
  }
  if (item.coRecommended) {
    return {
      Glyph: IconUsers,
      text: now`Readers like you also recommended this`,
      brief: now`Similar readers recommend it`,
    }
  }
  if (item.tasteMatch) {
    return { Glyph: IconHeartFilled, text: now`Close to your taste`, second: now`Matches your taste` }
  }
  return { Glyph: IconIntersect, text: now`Similar feel` }
}

/**
 * The card's reason, for the detail modal's kicker. Null where the card would only say "Similar
 * feel", which is every pick off a catalogue or cohort rail: those carry no recommender fields.
 */
export function engineReason(item: RecommendationItem): Pick<EngineWhy, 'Glyph' | 'text'> | null {
  const known =
    (item.relationKind && item.relatedToTitle) ||
    item.becauseOfTitle ||
    item.authorMatch ||
    item.coRead ||
    item.coRecommended ||
    item.tasteMatch
  return known ? engineWhy(item) : null
}

export const leadLine = (tag: string) => now`You like ${tag}`
const secondLine = ({ second, brief, text }: EngineWhy) => second ?? brief ?? text

/** The reason of a row in a list: what its card would say, on one line. `lead` is the tag from `useLeads`. */
export function rowReason(item: RecommendationItem, lead: string | undefined): string | undefined {
  return lead === undefined ? engineReason(item)?.text : `${leadLine(lead)} · ${secondLine(engineWhy(item))}`
}

/**
 * The reason every card in a rail shares, or null when any card differs. A rail seeded from one
 * title (or one where the crowd pairs every pick with the same series) would otherwise print the
 * same "Fans of X" under every poster.
 */
function sharedWhy(items: RecommendationItem[]): EngineWhy | null {
  if (items.length < 2) return null
  const key = (why: EngineWhy) => (why.seed && why.rail ? `${why.seed.label}|${why.seed.id ?? why.seed.title}` : null)
  const first = engineWhy(items[0])
  const firstKey = key(first)
  if (firstKey == null) return null
  return items.every((item) => key(engineWhy(item)) === firstKey) ? first : null
}

/**
 * The cover of the series an engine card's reason names: the library's own when the reader owns it,
 * since that is the cover they know it by, else the catalogue's for a seed picked by hand.
 */
export function useSeedCover() {
  const coverFor = useLibraryCoverLookup()
  return (item: RecommendationItem) => {
    const seed = engineWhy(item).seed
    return seed ? coverFor(seed.id) ?? seed.thumb : null
  }
}

/** The footer of an engine card: why this pick is here, in one of four shapes of the same height. */
function EngineFooter({
  item,
  seedCoverUrl,
  reasonInRail,
  why,
  lead,
}: Pick<EngineCardProps, 'item' | 'seedCoverUrl' | 'reasonInRail' | 'why' | 'lead'>) {
  useLanguage()
  // Tags before genres: "Time Loop" says what a pick is, "Action" says what a third of the
  // catalogue is. The chip row is one line tall and wraps, so only chips that fit whole show.
  // matchedTags is filtered against this series' spoiler flags by both recommendation paths.
  // Keep using that display-safe list rather than the detail view's full tag collection.
  const chips = [...item.matchedTags, ...item.matchedGenres].slice(0, 3)
  const chipRow = chips.length > 0 && (
    <span className="engine-why-chips">
      {chips.map((c) => (
        <TagChip key={c} size="sm" title={c}>
          {c}
        </TagChip>
      ))}
    </span>
  )
  // Kept even with no chips, so every card in the rail ends at the same height.
  if (reasonInRail) return <div className="engine-why">{chipRow}</div>

  const resolved: EngineWhy = why ?? engineWhy(item)
  const { Glyph, text, seed, brief } = resolved
  if (seed) {
    return (
      <div className="engine-why">
        <span className="engine-why-seed-row" title={text}>
          {seedCoverUrl && (
            <img {...fadeInImage} className="engine-why-seed" src={smallCoverUrl(seedCoverUrl)} alt="" loading="lazy" decoding="async" />
          )}
          <span className="engine-why-seed-body">
            <span className="engine-why-kind">
              <Glyph size={12} />
              <span>{seed.label}</span>
            </span>
            <span className="engine-why-seed-title">{seed.title}</span>
          </span>
        </span>
      </div>
    )
  }
  if (lead !== undefined && !why) {
    const first = leadLine(lead)
    return (
      <div className="engine-why" data-lead>
        <span className="engine-why-line" title={first}>
          <IconTag size={13} />
          <span className="engine-why-text">{first}</span>
        </span>
        <span className="engine-why-line" data-second title={text}>
          <Glyph size={13} />
          <span className="engine-why-text">{secondLine(resolved)}</span>
        </span>
      </div>
    )
  }
  return (
    <div className="engine-why">
      <span className="engine-why-line" title={text}>
        <Glyph size={13} />
        <span className="engine-why-text">{brief ?? text}</span>
      </span>
      {chipRow}
    </div>
  )
}

interface EngineCardProps extends CardProps {
  /** Cover of the library series the reason names. It stays recognisable when a long title is cut off. */
  seedCoverUrl?: string | null
  /** The rail already states this card's reason, so the footer carries only the matched tags. */
  reasonInRail?: boolean
  /** A reason the caller knows better than the item's own fields, shown as the footer's one line. */
  why?: Pick<EngineWhy, 'Glyph' | 'text'>
  /** The tag its list lets it lead with, from `useLeads`. */
  lead?: string
}

/**
 * Poster card for an engine rail: the catalogue card's poster, plus a footer carrying why this
 * pick is here.
 *
 * Memoized for the same reason `RecommendationCard` is.
 */
export const EngineCard = memo(function EngineCard({ seedCoverUrl, reasonInRail, why, lead, ...card }: EngineCardProps) {
  return (
    <CatalogueCard {...card} className="cover-card discover-card engine-card">
      <EngineFooter item={card.item} seedCoverUrl={seedCoverUrl} reasonInRail={reasonInRail} why={why} lead={lead} />
    </CatalogueCard>
  )
})

/**
 * A horizontal rail of {@link EngineCard}s. Same scroller as {@link DiscoverRailRow}, wider items.
 *
 * Use it for rows the *recommender* produced: Discover's "based on your recent activity", the
 * series page's "more like this", Home's "you might like". Catalogue rows (Trending, Popular, a
 * genre) stay on {@link DiscoverRailRow}, they are rankings, not claims about the reader, and so
 * does the reader-cohort rail, whose items hydrate from the dump and carry none of the per-item
 * grounds this card is built to show.
 */
/** Cards rendered synchronously on first paint; fills wide viewports while deferring offscreen tail cards. */
const INITIAL_RAIL_CARDS = 10

function useProgressiveItems<T>(items: T[]): T[] {
  const [expanded, setExpanded] = useState(items.length <= INITIAL_RAIL_CARDS)
  useEffect(() => {
    if (expanded || items.length <= INITIAL_RAIL_CARDS) return
    const id = requestAnimationFrame(() => {
      startTransition(() => setExpanded(true))
    })
    return () => cancelAnimationFrame(id)
  }, [expanded, items.length])
  return expanded || items.length <= INITIAL_RAIL_CARDS ? items : items.slice(0, INITIAL_RAIL_CARDS)
}

export function EngineRailRow({
  items,
  seriesIdFor,
  onOpen,
  savedFrom,
  fromShelf = false,
  end,
}: {
  items: RecommendationItem[]
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  savedFrom?: ShortlistSource
  /** The picks come from the reader's whole shelf, not from series chosen by hand: each leads with a tag. */
  fromShelf?: boolean
  /** Stands after the last card. */
  end?: ReactNode
}) {
  const seedCover = useSeedCover()
  const leadOf = useLeads(items, fromShelf)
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
      <Rail engine end={visibleItems.length === items.length && end}>
        {visibleItems.map((item) => (
          <div key={item.providerId} className="discover-rail-item" data-reflow={`title:${item.providerId}`}>
            <EngineCard
              item={item}
              inLibrarySeriesId={seriesIdFor(item)}
              onOpen={onOpen}
              seedCoverUrl={seedCover(item)}
              savedFrom={savedFrom}
              reasonInRail={shared != null}
              lead={leadOf(item)}
            />
          </div>
        ))}
      </Rail>
    </>
  )
}

/** A single horizontal-scroll rail of poster cards. */
export function DiscoverRailRow({
  items,
  seriesIdFor,
  onOpen,
  showReason = false,
  savedFrom,
  reasonOf,
  end,
}: {
  items: RecommendationItem[]
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  savedFrom?: ShortlistSource
  /**
   * Rails hide the reason line by default: a catalogue rail is a row of covers you skim, and every
   * card carrying "Because: Action, Drama" is noise where the rail's own heading already said why
   * these are here. A rail whose picks need defending individually, "More like this", where the
   * whole point is which parts of the seed a candidate picked up, opts in.
   */
  showReason?: boolean
  /** A reason line of the rail's own, per card, in place of the default one. */
  reasonOf?: (item: RecommendationItem) => string | null
  /** Stands after the last card. */
  end?: ReactNode
}) {
  const visibleItems = useProgressiveItems(items)
  return (
    <Rail end={visibleItems.length === items.length && end}>
      {visibleItems.map((item) => (
        <div key={item.providerId} className="discover-rail-item" data-reflow={`title:${item.providerId}`}>
          <RecommendationCard
            item={item}
            inLibrarySeriesId={seriesIdFor(item)}
            onOpen={onOpen}
            reasonOverride={reasonOf ? reasonOf(item) : showReason ? undefined : null}
            savedFrom={savedFrom}
          />
        </div>
      ))}
    </Rail>
  )
}
