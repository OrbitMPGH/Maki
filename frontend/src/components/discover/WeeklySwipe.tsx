import { useEffect, useEffectEvent, useRef, useState, type KeyboardEvent } from 'react'
import { ActionIcon, Button } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useNavigate } from 'react-router-dom'
import type { WeeklyIssue, WeeklyPick } from '../../api/discoverWeekly'
import type { RecommendationItem } from '../../api/hooks'
import type { ShortlistSource } from '../../api/shortlist'
import { useAuth } from '../../auth/AuthProvider'
import { formatFixedDecimal, formatWeekRange } from '../../format'
import { useLabel } from '../../i18n-context'
import { reduceMotion } from '../../lib/a11yPrefs'
import { heroCoverUrl } from '../../lib/coverSrcSet'
import {
  IconBook,
  IconBookmark,
  IconBookmarkFilled,
  IconCheck,
  IconInfoCircle,
  IconIntersect,
  IconPlus,
  IconStarFilled,
} from '../../lib/icons'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { cleanSynopsis } from '../../lib/synopsis'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'
import { TagChip } from '../ui/TagChip'
import { seriesStatusVisual, statusToken } from '../ui/status'
import { useShortlistToggle } from './shortlistActions'
import { weeklyReasonText } from './weeklyReason'

/** Safari before 26.2 has no `scrollend`: a row that has not moved for this long is at rest. */
const AT_REST_MS = 120

/**
 * The week's picks on a phone: covers to swipe, and the words of the one in the middle under them. The
 * browser moves and settles the row (scroll snap); this only reads which cover it stopped on.
 */
export function WeeklySwipe({
  issue,
  selected,
  onSelect,
  seriesIdFor,
  shortlisted,
  source,
  onOpen,
}: {
  issue: WeeklyIssue
  selected: number
  onSelect: (index: number) => void
  seriesIdFor: (item: RecommendationItem) => number | null
  shortlisted: Set<number> | null | undefined
  source: ShortlistSource
  onOpen: (index: number) => void
}) {
  const { t } = useLingui()
  const { picks } = issue
  const count = picks.length
  const track = useRef<HTMLDivElement>(null)
  const faces = useRef<(HTMLButtonElement | null)[]>([])

  /** How far the row would scroll to have this cover in the middle. Signed, so it holds right to left. */
  const distanceTo = (index: number) => {
    const row = track.current?.getBoundingClientRect()
    const face = faces.current[index]?.getBoundingClientRect()
    return row && face ? face.left + face.width / 2 - row.left - row.width / 2 : null
  }
  const bring = (index: number, behavior: ScrollBehavior = scrollBehavior()) => {
    const row = track.current
    const away = distanceTo(index)
    // Not `scrollBy`: that one stops at the next cover (`scroll-snap-stop`).
    if (row && away) row.scrollTo({ left: row.scrollLeft + away, behavior })
  }

  const settled = useEffectEvent(() => {
    let nearest = selected
    let least = Infinity
    for (let i = 0; i < count; i++) {
      const away = distanceTo(i)
      if (away !== null && Math.abs(away) < least) {
        least = Math.abs(away)
        nearest = i
      }
    }
    if (nearest !== selected) onSelect(nearest)
  })
  const resized = useEffectEvent(() => bring(selected, 'instant'))

  useEffect(() => {
    const row = track.current
    if (!row) return
    let held = false
    let timer = 0
    let width = 0
    const rest = () => {
      window.clearTimeout(timer)
      if (!held && row.clientWidth > 0) settled()
    }
    const moved = () => {
      window.clearTimeout(timer)
      timer = window.setTimeout(rest, AT_REST_MS)
    }
    const press = () => (held = true)
    const letGo = () => {
      held = false
      moved()
    }
    const passive = { passive: true }
    row.addEventListener('scroll', moved, passive)
    row.addEventListener('scrollend', rest, passive)
    row.addEventListener('touchstart', press, passive)
    row.addEventListener('touchend', letGo, passive)
    row.addEventListener('touchcancel', letGo, passive)
    // The first size, a turned phone, and a kept page that comes back all start on the chosen pick.
    const observer = new ResizeObserver(() => {
      if (row.clientWidth === width) return
      width = row.clientWidth
      if (width > 0) resized()
    })
    observer.observe(row)
    return () => {
      window.clearTimeout(timer)
      observer.disconnect()
      row.removeEventListener('scroll', moved)
      row.removeEventListener('scrollend', rest)
      row.removeEventListener('touchstart', press)
      row.removeEventListener('touchend', letGo)
      row.removeEventListener('touchcancel', letGo)
    }
  }, [])

  const onKeyDown = (e: KeyboardEvent<HTMLButtonElement>, index: number) => {
    const forward = document.documentElement.dir === 'rtl' ? 'ArrowLeft' : 'ArrowRight'
    const step = e.key === forward ? 1 : e.key === 'ArrowLeft' || e.key === 'ArrowRight' ? -1 : 0
    const next = index + step
    if (!step || next < 0 || next >= count) return
    e.preventDefault()
    faces.current[next]?.focus({ preventScroll: true })
    bring(next)
  }

  const pick = picks[selected]
  return (
    <>
      <div className="weekly-track" ref={track} role="group" aria-label={t`Picks for ${formatWeekRange(issue.week, true)}`}>
        {picks.map((p, i) => (
          <Face
            key={p.item.providerId}
            ref={(el) => {
              faces.current[i] = el
            }}
            pick={p}
            current={i === selected}
            owned={seriesIdFor(p.item) != null}
            saved={shortlisted?.has(Number(p.item.providerId)) ?? false}
            onPress={() => (i === selected ? onOpen(i) : bring(i))}
            onKeyDown={(e) => onKeyDown(e, i)}
          />
        ))}
      </div>
      {count > 1 && (
        <div className="weekly-dots">
          {picks.map((p, i) => {
            const number = i + 1
            return (
              <button
                key={p.item.providerId}
                type="button"
                aria-label={t`Pick ${number} of ${count}`}
                aria-current={i === selected ? 'true' : undefined}
                onClick={() => bring(i)}
              />
            )
          })}
        </div>
      )}
      {/* All of them stand in one cell, so the box is as tall as the tallest and nothing below it moves. */}
      <div className="weekly-words">
        {picks.map((p, i) => (
          <Words key={p.item.providerId} pick={p} shown={i === selected} onDetails={() => onOpen(i)} />
        ))}
      </div>
      <Actions
        key={pick.item.providerId}
        item={pick.item}
        ownedId={seriesIdFor(pick.item)}
        source={source}
        onDetails={() => onOpen(selected)}
      />
    </>
  )
}

function Face({
  pick,
  current,
  owned,
  saved,
  onPress,
  onKeyDown,
  ref,
}: {
  pick: WeeklyPick
  current: boolean
  owned: boolean
  saved: boolean
  onPress: () => void
  onKeyDown: (e: KeyboardEvent<HTMLButtonElement>) => void
  ref: (el: HTMLButtonElement | null) => void
}) {
  const { t } = useLingui()
  const { item } = pick
  const cover = heroCoverUrl(item)
  const mark = owned ? t`In library` : saved ? t`Shortlisted` : null
  return (
    <button
      type="button"
      ref={ref}
      className="weekly-face"
      aria-current={current ? 'true' : undefined}
      aria-label={[item.title, weeklyReasonText(pick.reason), mark].filter(Boolean).join('. ')}
      // One stop for the row; the arrow keys and the dots go to the others.
      tabIndex={current ? 0 : -1}
      onClick={onPress}
      onKeyDown={onKeyDown}
      style={thumbHashStyle(item.thumbHash)}
    >
      {cover ? (
        <img {...fadeInImage} src={cover} alt="" loading="lazy" decoding="async" />
      ) : (
        <span className="weekly-spine-blank">{item.title}</span>
      )}
      {owned ? (
        <span className="weekly-face-owned" aria-hidden>
          <IconCheck size={13} />
          {mark}
        </span>
      ) : saved ? (
        <span className="weekly-spine-flag" aria-hidden>
          <IconBookmarkFilled size={12} />
        </span>
      ) : null}
    </button>
  )
}

function Words({ pick, shown, onDetails }: { pick: WeeklyPick; shown: boolean; onDetails: () => void }) {
  const label = useLabel()
  const { item } = pick
  const status = seriesStatusVisual(item.status)
  const chapters = item.totalChapters
  const author = pick.authors[0]
  const synopsis = cleanSynopsis(item.description)
  return (
    <div className="weekly-word" data-shown={shown || undefined} inert={!shown}>
      <div className="weekly-why">
        <span>
          <IconIntersect size={16} aria-hidden />
          {weeklyReasonText(pick.reason, true)}
        </span>
      </div>
      <h3 className="weekly-title" title={item.title}>
        <button type="button" onClick={onDetails}>
          {item.title}
        </button>
      </h3>
      {author && <span className="weekly-author">{author}</span>}
      <div className="weekly-meta">
        {item.rating != null && (
          <span className="weekly-score">
            <IconStarFilled size={18} style={{ color: 'var(--rating)' }} aria-hidden />
            {formatFixedDecimal(item.rating / 10, 1)}
          </span>
        )}
        <span>
          <span className="weekly-status" style={{ color: `var(--${statusToken(status.color)})` }}>
            <status.Icon size={14} aria-hidden />
            {label(status.label)}
          </span>
        </span>
        {chapters ? (
          <span>
            <Plural value={chapters} one="# chapter" other="# chapters" />
          </span>
        ) : null}
      </div>
      {synopsis ? (
        <p className="weekly-blurb">{synopsis}</p>
      ) : pick.genres.length > 0 ? (
        <div className="weekly-chips">
          {pick.genres.slice(0, 3).map((g) => (
            <TagChip key={g} size="sm">
              {g}
            </TagChip>
          ))}
        </div>
      ) : null}
    </div>
  )
}

function Actions({
  item,
  ownedId,
  source,
  onDetails,
}: {
  item: RecommendationItem
  ownedId: number | null
  source: ShortlistSource
  onDetails: () => void
}) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const { can } = useAuth()
  const { title } = item
  const { saved, usable, toggle } = useShortlistToggle(item.providerId, title, source, item.thumbUrl ?? item.coverUrl)
  const [pops, setPops] = useState(0)
  return (
    <div className="weekly-swipe-actions">
      {ownedId != null ? (
        <Button
          className="weekly-primary"
          size="md"
          leftSection={<IconBook size={16} />}
          onClick={() => navigate(`/series/${ownedId}`)}
          aria-label={t`Open series: ${item.title}`}
        >
          <Trans>Open series</Trans>
        </Button>
      ) : (
        <Button
          className="weekly-primary"
          size="md"
          leftSection={<IconPlus size={16} />}
          onClick={onDetails}
          aria-label={can('AddSeries') ? t`View and add ${title}` : t`Request: ${item.title}`}
        >
          {can('AddSeries') ? <Trans>View and add</Trans> : <Trans>Request</Trans>}
        </Button>
      )}
      {ownedId == null && usable && (
        <ActionIcon
          variant={saved ? 'light' : 'default'}
          aria-pressed={saved}
          aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
          onClick={() => {
            if (!saved && !reduceMotion()) setPops((n) => n + 1)
            toggle()
          }}
        >
          <span key={pops} className="shortlist-icon" data-pop={pops > 0 || undefined}>
            {saved ? <IconBookmarkFilled size={18} /> : <IconBookmark size={18} />}
          </span>
        </ActionIcon>
      )}
      {/* For a pick that isn't owned the main button opens them. */}
      {ownedId != null && (
        <ActionIcon variant="default" aria-label={t`Details`} onClick={onDetails}>
          <IconInfoCircle size={18} />
        </ActionIcon>
      )}
    </div>
  )
}
