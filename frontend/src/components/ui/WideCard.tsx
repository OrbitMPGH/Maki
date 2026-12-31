import '../../styles/rails.css'
import { useRef, type ComponentProps, type ReactNode } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconBookmark, IconBookmarkFilled, IconPlus, IconTag } from '../../lib/icons'
import type { RecommendationItem } from '../../api/hooks'
import type { ShortlistSource } from '../../api/shortlist'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { cardPress } from '../discover/cardPress'
import { useShortlistToggle } from '../discover/shortlistActions'
import { useLeads } from '../discover/useLeads'
import { DiscoverRailRow, engineReason, EngineRailRow, useOnItsWay, type OpenItem } from './DiscoverRail'
import { ProgressBar } from './ProgressBar'
import { useWideCards } from './railPairs'
import { Reflow } from './Reflow'
import { ScoreInline } from './ScoreInline'
import { seriesStatusVisual, statusColor } from './status'
import { Thumb } from './Thumb'

/** One title in a row of its own: larger, so its card stands as tall as the covers beside it. */
export const wideCover = (count: number) => (count === 1 ? 132 : 60)

/**
 * A title lying down: its cover, what it is to the reader, its name and a foot. `title` holds a
 * `.wide-card-open` link or button, which stretches over the whole card.
 */
export function WideCard({
  kicker,
  badge,
  cover,
  coverWidth = 72,
  thumbHash,
  title,
  foot,
  here,
  ...rest
}: {
  kicker: ReactNode
  badge?: ReactNode
  cover: string | null | undefined
  coverWidth?: number
  thumbHash?: string | null
  title: ReactNode
  foot: ReactNode
  /** The series the page is about, which leads nowhere. */
  here?: boolean
} & Omit<ComponentProps<'div'>, 'title' | 'className' | 'role'>) {
  return (
    <div {...rest} className="wide-card" role="listitem" data-here={here || undefined} aria-current={here || undefined}>
      <Thumb src={cover} width={coverWidth} size="lg" thumbHash={thumbHash} />
      <div className="wide-card-body">
        <div className="wide-card-head">
          <span>{kicker}</span>
          {badge}
        </div>
        <div className="wide-card-title">{title}</div>
        {foot}
      </div>
    </div>
  )
}

/** What a card says first when it has no reason to give. */
export function StatusKicker({ status }: { status: string }) {
  const label = useLabel()
  if (!status || status === 'Unknown') return null
  const { Icon, color, label: name } = seriesStatusVisual(status)
  return (
    <span className="wide-card-status">
      <Icon size={13} color={statusColor(color)} aria-hidden />
      {label(name)}
    </span>
  )
}

/** The status as its sign alone, for the small line of a card that says something else first. */
function StatusSign({ status }: { status: string }) {
  const label = useLabel()
  if (!status || status === 'Unknown') return null
  const { Icon, color, label: name } = seriesStatusVisual(status)
  return (
    <span className="wide-card-sign" role="img" aria-label={label(name)}>
      <Icon size={14} color={statusColor(color)} aria-hidden />
    </span>
  )
}

/** The foot of a card for a series in the library. */
export function ReadFoot({ read, readable }: { read: number; readable: number }) {
  return (
    <div className="wide-card-foot" data-progress>
      {readable > 0 ? (
        <>
          <span>
            <Trans>
              Read {read} of {readable}
            </Trans>
          </span>
          <ProgressBar kind="read" value={read} max={readable} />
        </>
      ) : (
        <span>
          <Trans>No chapters on disk</Trans>
        </span>
      )}
    </div>
  )
}

/** A catalogue title. Everything on it but the bookmark opens its window, where it is added. */
export function CatalogueWideCard({
  item,
  kicker,
  coverWidth,
  owned = false,
  savedFrom,
  offer = false,
  onOpen,
}: {
  item: RecommendationItem
  /** What it is to the reader. Without one: why it was picked, else its status. */
  kicker?: ReactNode
  coverWidth?: number
  owned?: boolean
  savedFrom: ShortlistSource
  /** The button says Add, or Request, where the row is about getting the title. */
  offer?: boolean
  onOpen: OpenItem
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const { title, year, totalChapters } = item
  const cover = item.thumbUrlHiDpi && coverWidth && coverWidth > 100 ? item.thumbUrlHiDpi : (item.thumbUrl ?? item.thumbUrlHiDpi ?? item.coverUrl)
  const { saved, usable, toggle } = useShortlistToggle(item.providerId, title, savedFrom, cover)
  const canAdd = can('AddSeries')
  const onItsWay = useOnItsWay(item.providerId)
  const offered = usable && !owned && !onItsWay
  const open = () => onOpen(item, savedFrom)
  return (
    <WideCard
      // A row about getting titles isn't a suggestion, so there is nothing to wave away in it.
      {...(offered && !offer && cardPress({ providerId: item.providerId, title, cover, savedFrom }))}
      data-reflow={`title:${item.providerId}`}
      kicker={onItsWay ? t`On its way` : (kicker ?? engineReason(item)?.text ?? <StatusKicker status={item.status} />)}
      badge={!offer && item.rating != null && <ScoreInline score={item.rating} />}
      cover={cover}
      coverWidth={coverWidth}
      thumbHash={item.thumbHash}
      title={
        <button type="button" className="wide-card-open" onClick={open}>
          {title}
        </button>
      }
      foot={
        <div className="wide-card-foot">
          <span className="wide-card-facts">
            {offer && item.rating != null && <ScoreInline score={item.rating} />}
            {offer && <StatusSign status={item.status} />}
            {year}
            {year && totalChapters ? ' · ' : null}
            {totalChapters ? <Trans>{totalChapters} ch.</Trans> : null}
          </span>
          <span className="wide-card-actions">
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
            {offer && !onItsWay ? (
              <Button
                size="compact-sm"
                variant="light"
                leftSection={canAdd ? <IconPlus size={16} /> : undefined}
                aria-label={canAdd ? t`Add ${title}` : t`Request ${title}`}
                onClick={open}
              >
                {canAdd ? <Trans>Add</Trans> : <Trans>Request</Trans>}
              </Button>
            ) : (
              <Button size="compact-sm" variant="light" aria-label={t`Open ${title}`} onClick={open}>
                <Trans>Open</Trans>
              </Button>
            )}
          </span>
        </div>
      }
    />
  )
}

/** The titles of a rail that shares its row, one under the other. */
export function WideCards({ children }: { children: ReactNode }) {
  const ref = useRef<HTMLDivElement>(null)
  return (
    <div ref={ref} className="wide-cards" role="list">
      <Reflow within={ref} kind="card">
        {children}
      </Reflow>
    </div>
  )
}

/**
 * A rail of catalogue titles that can lead a shared row: its one or two titles are wide cards there,
 * and a rail as ever everywhere else.
 */
export function CatalogueRail({
  engine = false,
  fromShelf = false,
  items,
  seriesIdFor,
  onOpen,
  savedFrom,
  end,
}: {
  /** Picks of the recommender, whose cards say why they are here. */
  engine?: boolean
  /** As on `EngineRailRow`: each leads with a tag. */
  fromShelf?: boolean
  items: RecommendationItem[]
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  savedFrom: ShortlistSource
  end?: ReactNode
}) {
  const wide = useWideCards(items.length)
  const leadOf = useLeads(items, wide && fromShelf)
  if (wide) {
    return (
      <WideCards>
        {items.map((item) => {
          const lead = leadOf(item)
          return (
            <CatalogueWideCard
              key={item.providerId}
              item={item}
              kicker={
                lead && (
                  <span className="wide-card-lead">
                    <IconTag size={13} aria-hidden />
                    {lead}
                  </span>
                )
              }
              coverWidth={wideCover(items.length)}
              owned={seriesIdFor(item) !== null}
              savedFrom={savedFrom}
              onOpen={onOpen}
            />
          )
        })}
      </WideCards>
    )
  }
  const row = { items, seriesIdFor, onOpen, savedFrom, end }
  return engine ? <EngineRailRow {...row} fromShelf={fromShelf} /> : <DiscoverRailRow {...row} />
}
