import '../../styles/discover-weekly.css'
import { useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type CSSProperties, type KeyboardEvent, type RefObject } from 'react'
import { flushSync } from 'react-dom'
import { Button } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useNavigate, useSearchParams } from 'react-router-dom'
import {
  IconArrowBackUp,
  IconBook,
  IconBookmarkFilled,
  IconCalendar,
  IconCheck,
  IconChevronDown,
  IconChevronLeft,
  IconChevronRight,
  IconClock,
  IconIntersect,
  IconPlus,
  IconStarFilled,
} from '../../lib/icons'
import {
  useDiscoverWeekly,
  useDiscoverWeeklyHistory,
  type WeeklyIssue,
  type WeeklyPick,
} from '../../api/discoverWeekly'
import type { RecommendationItem } from '../../api/hooks'
import { useShortlistIds, type ShortlistSource } from '../../api/shortlist'
import { useAuth } from '../../auth/AuthProvider'
import { fadeInImage } from '../../lib/useImageReveal'
import { heroCoverUrl, smallCoverUrl } from '../../lib/coverSrcSet'
import { thumbHashStyle } from '../../lib/thumbhash'
import { cleanSynopsis } from '../../lib/synopsis'
import { formatDay, formatFixedDecimal, formatWeekRange, parseDay, weekdayName } from '../../format'
import { useLabel } from '../../i18n-context'
import { TYPE_LABELS } from '../CatalogueFilters'
import { HeroChips } from '../series/HeroChips'
import { ListError } from '../ui/ListState'
import { Menu } from '../ui/Menu'
import { TagChip } from '../ui/TagChip'
import type { OpenItem } from '../ui/DiscoverRail'
import { ShortlistButton } from './ShortlistButton'
import { WeeklySwipe } from './WeeklySwipe'
import { weeklyReasonText } from './weeklyReason'

// ---------------------------------------------------------------- shared week

const WEEK_KEY = 'maki.discoverWeekly.week'
/** Used only where the browser refuses session storage (some private windows). */
let fallbackWeek: string | null = null
const listeners = new Set<() => void>()

function readSelectedWeek(): string | null {
  try {
    return sessionStorage.getItem(WEEK_KEY)
  } catch {
    return fallbackWeek
  }
}

function setSelectedWeek(week: string | null) {
  fallbackWeek = week
  try {
    if (week) sessionStorage.setItem(WEEK_KEY, week)
    else sessionStorage.removeItem(WEEK_KEY)
  } catch {
    // Kept in memory instead, for this page load.
  }
  for (const listener of listeners) listener()
}

/**
 * The week Discover shows. Null is the current week. Kept for the browser session only.
 */
export function useWeeklySelection(): [string | null, (week: string | null) => void] {
  const week = useSyncExternalStore(
    (listener) => {
      listeners.add(listener)
      return () => listeners.delete(listener)
    },
    readSelectedWeek,
    () => null,
  )
  return [week, setSelectedWeek]
}

/** The selected week's issue, falling back to the current week when the remembered one is gone. */
function useSelectedIssue(enabled: boolean) {
  const [week, setWeek] = useWeeklySelection()
  const query = useDiscoverWeekly(week, enabled)
  const data = query.data
  const failed = query.isError
  useEffect(() => {
    // A remembered week that is now the current one, in the future, missing or unreadable reads as this week.
    if (week && (failed || (data && (data.isCurrent || data.state === 'Missing')))) setWeek(null)
  }, [week, data, failed, setWeek])
  return { ...query, week, setWeek }
}

const weeklySource = (week: string): ShortlistSource => ({ savedFrom: 'rail:weekly', savedFromDetail: week })

// ---------------------------------------------------------------- heading and week menu

function WeeklyHeading({
  issue,
  onWeek,
  shortlisted,
}: {
  issue: WeeklyIssue | undefined
  onWeek: (week: string | null) => void
  shortlisted: Set<number> | null | undefined
}) {
  const { t } = useLingui()
  const archived = issue != null && !issue.isCurrent
  return (
    <div className="section-header weekly-heading">
      <span className="section-header-lead">
        <span className="section-header-icon" aria-hidden>
          <IconCalendar size={21} />
        </span>
        <h2 className="section-header-title">
          <Trans>Discover Weekly</Trans>
        </h2>
        {issue && (
          <span className="section-header-count" title={formatWeekRange(issue.week, true)}>
            {formatWeekRange(issue.week)}
          </span>
        )}
        {archived && (
          <span className="weekly-earlier-pill">
            <Trans>Earlier week</Trans>
          </span>
        )}
      </span>
      <span className="section-header-rule" aria-hidden />
      {issue && (
        <div className="section-header-end weekly-heading-end">
          {archived && (
            <Button
              size="xs"
              variant="default"
              className="weekly-now"
              leftSection={<IconArrowBackUp size={16} />}
              onClick={() => onWeek(null)}
            >
              <Trans>Back to this week</Trans>
            </Button>
          )}
          <span className="weekly-step" role="group" aria-label={t`Change week`}>
            <Button
              size="xs"
              variant="default"
              aria-label={t`Earlier week`}
              disabled={!issue.earlierWeek}
              onClick={() => issue.earlierWeek && onWeek(issue.earlierWeek)}
            >
              <IconChevronLeft size={16} />
            </Button>
            <Button
              size="xs"
              variant="default"
              aria-label={t`Later week`}
              disabled={!issue.laterWeek}
              onClick={() => issue.laterWeek && onWeek(issue.laterWeek === issue.currentWeek ? null : issue.laterWeek)}
            >
              <IconChevronRight size={16} />
            </Button>
          </span>
          <WeekMenu issue={issue} onWeek={onWeek} shortlisted={shortlisted} />
        </div>
      )}
    </div>
  )
}

function WeekMenu({
  issue,
  onWeek,
  shortlisted,
}: {
  issue: WeeklyIssue
  onWeek: (week: string | null) => void
  shortlisted: Set<number> | null | undefined
}) {
  const [opened, setOpened] = useState(false)
  const history = useDiscoverWeeklyHistory(opened)
  const weeks = history.data?.pages.flatMap((p) => p.weeks) ?? []
  return (
    <Menu opened={opened} onChange={setOpened} position="bottom-end" width={348} withinPortal>
      <Menu.Target>
        <Button size="xs" variant="subtle" rightSection={<IconChevronDown size={12} />}>
          <Trans>Previous weeks</Trans>
        </Button>
      </Menu.Target>
      <Menu.Dropdown className="weekly-menu">
        <Menu.Label>
          <Trans>Every week you have had</Trans>
        </Menu.Label>
        {history.isLoading && (
          <Menu.Item disabled>
            <Trans>Loading weeks</Trans>
          </Menu.Item>
        )}
        {weeks.map((w) => {
          const current = w.week === issue.currentWeek
          const saved = shortlisted ? w.ids.filter((id) => shortlisted.has(id)).length : 0
          return (
            <Menu.Item
              key={w.week}
              className="weekly-menu-row"
              aria-current={w.week === issue.week ? 'true' : undefined}
              onClick={() => onWeek(current ? null : w.week)}
            >
              <span className="weekly-menu-text">
                <b>{formatWeekRange(w.week, true)}</b>
                <span>
                  {current ? <Trans>This week</Trans> : <Plural value={w.count} one="# pick" other="# picks" />}
                  {saved > 0 && (
                    <>
                      {' · '}
                      <Trans>{saved} shortlisted</Trans>
                    </>
                  )}
                </span>
              </span>
              <span className="weekly-menu-thumbs" aria-hidden>
                {w.thumbs.map((thumb) => (
                  <img
                    key={thumb.providerId}
                    src={smallCoverUrl(thumb.thumbUrl) ?? thumb.thumbUrl ?? undefined}
                    style={thumbHashStyle(thumb.thumbHash)}
                    alt=""
                    loading="lazy"
                  />
                ))}
              </span>
            </Menu.Item>
          )
        })}
        {history.isError && (
          <Menu.Item
            color="red"
            closeMenuOnClick={false}
            onClick={() => void (history.isFetchNextPageError ? history.fetchNextPage() : history.refetch())}
          >
            <Trans>Couldn't load earlier weeks. Try again</Trans>
          </Menu.Item>
        )}
        {history.hasNextPage && !history.isFetchNextPageError && (
          <Menu.Item closeMenuOnClick={false} onClick={() => void history.fetchNextPage()}>
            <Trans>Show older weeks</Trans>
          </Menu.Item>
        )}
        <div className="weekly-menu-foot">
          <Trans>A week keeps its picks and their order.</Trans>
        </div>
      </Menu.Dropdown>
    </Menu>
  )
}

// ---------------------------------------------------------------- empty states

function WeeklyEmpty({ issue }: { issue: WeeklyIssue }) {
  const navigate = useNavigate()
  const hiddenSince = issue.state === 'Ready'
  return (
    <div className="weekly-empty">
      <IconCalendar size={40} className="weekly-empty-icon" aria-hidden />
      <div className="weekly-empty-text">
        {issue.state === 'InsufficientSignals' ? (
          <>
            <b>
              <Trans>No picks this week</Trans>
            </b>
            <p>
              <Trans>Discover Weekly chooses from series you read or rate. Read or rate a few and picks arrive with the next week.</Trans>
            </p>
            <div className="weekly-empty-actions">
              <Button onClick={() => navigate('/discover/taste')}>
                <Trans>Rate series</Trans>
              </Button>
              <Button variant="default" onClick={() => navigate('/add')}>
                <Trans>Browse the catalogue</Trans>
              </Button>
            </div>
          </>
        ) : issue.state === 'CatalogueUnavailable' ? (
          <>
            <b>
              <Trans>Picks need the local catalogue</Trans>
            </b>
            <p>
              <Trans>Discover Weekly chooses from the local MangaBaka database (Settings, then Metadata). Picks arrive once it is installed.</Trans>
            </p>
          </>
        ) : (
          <>
            <b>{hiddenSince ? <Trans>Nothing left to show this week</Trans> : <Trans>Nothing new matched this week</Trans>}</b>
            <p>
              {hiddenSince ? (
                <Trans>This week's picks are hidden or no longer available to you.</Trans>
              ) : (
                <Trans>Everything that fit was already in your library, on your shortlist or picked before. Exploring more titles gives next week more to choose from.</Trans>
              )}
            </p>
            <div className="weekly-empty-actions">
              <Button variant="default" onClick={() => navigate('/add')}>
                <Trans>Browse the catalogue</Trans>
              </Button>
            </div>
          </>
        )}
      </div>
    </div>
  )
}

// ---------------------------------------------------------------- Discover: the stage

function weekdayIndex(monday: string): number {
  const start = parseDay(monday)
  const now = new Date()
  const today = new Date(now.getFullYear(), now.getMonth(), now.getDate())
  return Math.min(6, Math.max(0, Math.round((today.getTime() - start.getTime()) / 86_400_000)))
}

function WeekTicks({ monday }: { monday: string }) {
  const { t } = useLingui()
  const today = weekdayIndex(monday)
  const day = weekdayName(today)
  const n = today + 1
  return (
    <span className="weekly-ticks" role="img" aria-label={t`${day}, day ${n} of 7`}>
      {Array.from({ length: 7 }, (_, i) => (
        <span key={i} data-today={i === today || undefined} data-past={i < today || undefined}>
          {weekdayName(i, 'narrow')}
        </span>
      ))}
    </span>
  )
}

function PickInfo({
  pick,
  ownedId,
  source,
  onDetails,
}: {
  pick: WeeklyPick
  ownedId: number | null
  source: ShortlistSource
  onDetails: () => void
}) {
  const { t } = useLingui()
  const label = useLabel()
  const navigate = useNavigate()
  const { can } = useAuth()
  const { item } = pick
  const { title } = item
  const typeLabel = pick.type ? (TYPE_LABELS[pick.type] ? label(TYPE_LABELS[pick.type]) : pick.type) : null
  const synopsis = cleanSynopsis(item.description)
  const author = pick.authors[0]
  const chapters = item.totalChapters
  return (
    <div className="weekly-info">
      <div className="weekly-why">
        <IconIntersect size={16} aria-hidden />
        <span>{weeklyReasonText(pick.reason)}</span>
      </div>
      <h3 className="weekly-title">
        <button type="button" onClick={onDetails}>
          {item.title}
        </button>
      </h3>
      <div className="weekly-pills">
        {ownedId != null && (
          <span className="series-hero-status" style={{ color: 'var(--ok)', background: 'var(--ok-soft)' }}>
            <IconCheck size={13} />
            <Trans>In library</Trans>
          </span>
        )}
        <HeroChips status={item.status} contentRating={null} typeLabel={typeLabel} year={item.year} />
      </div>
      {(item.rating != null || chapters || author) && (
        <div className="weekly-meta">
          {item.rating != null && (
            <span className="weekly-score">
              <IconStarFilled size={18} style={{ color: 'var(--rating)' }} aria-hidden />
              {formatFixedDecimal(item.rating / 10, 1)}
            </span>
          )}
          {chapters ? (
            <span>
              <Plural value={chapters} one="# chapter" other="# chapters" />
            </span>
          ) : null}
          {author && <span>{author}</span>}
        </div>
      )}
      {synopsis && <p className="weekly-blurb">{synopsis}</p>}
      {pick.genres.length > 0 && (
        <div className="weekly-chips">
          {pick.genres.slice(0, 4).map((g) => (
            <TagChip key={g} size="sm">
              {g}
            </TagChip>
          ))}
        </div>
      )}
      <div className="weekly-actions">
        {ownedId != null ? (
          <Button
            className="weekly-primary"
            leftSection={<IconBook size={16} />}
            onClick={() => navigate(`/series/${ownedId}`)}
            aria-label={t`Open series: ${item.title}`}
          >
            <Trans>Open series</Trans>
          </Button>
        ) : (
          <Button
            className="weekly-primary"
            leftSection={<IconPlus size={16} />}
            onClick={onDetails}
            aria-label={can('AddSeries') ? t`View and add ${title}` : t`Request: ${item.title}`}
          >
            {can('AddSeries') ? <Trans>View and add</Trans> : <Trans>Request</Trans>}
          </Button>
        )}
        {ownedId == null && <ShortlistButton providerId={item.providerId} title={item.title} cover={item.thumbUrl ?? item.coverUrl} source={source} inline />}
        {/* For a pick that isn't owned the main button opens them. */}
        {ownedId != null && (
          <Button variant="subtle" color="var(--ink-2)" onClick={onDetails}>
            <Trans>Details</Trans>
          </Button>
        )}
      </div>
    </div>
  )
}

function Spine({
  pick,
  index,
  selected,
  owned,
  saved,
  reason,
  onSelect,
  onOpen,
  onKeyDown,
  register,
}: {
  pick: WeeklyPick
  index: number
  selected: boolean
  owned: boolean
  saved: boolean
  reason: string
  onSelect: (i: number) => void
  onOpen: (i: number) => void
  onKeyDown: (e: KeyboardEvent<HTMLButtonElement>, i: number) => void
  register: (i: number, el: HTMLButtonElement | null) => void
}) {
  const { t } = useLingui()
  const { item } = pick
  const cover = heroCoverUrl(item)
  const shortlistedNote = saved ? t`Shortlisted` : null
  return (
    <button
      type="button"
      ref={(el) => register(index, el)}
      className="weekly-spine"
      aria-pressed={selected}
      aria-label={[item.title, reason, shortlistedNote].filter(Boolean).join('. ')}
      onClick={() => (selected ? onOpen(index) : onSelect(index))}
      onKeyDown={(e) => onKeyDown(e, index)}
      style={thumbHashStyle(item.thumbHash)}
    >
      {cover ? (
        <img {...fadeInImage} src={cover} alt="" loading="lazy" decoding="async" />
      ) : (
        <span className="weekly-spine-blank">{item.title}</span>
      )}
      {owned ? (
        <span className="weekly-spine-flag" data-owned aria-hidden>
          <IconCheck size={12} />
        </span>
      ) : saved ? (
        <span className="weekly-spine-flag" aria-hidden>
          <IconBookmarkFilled size={12} />
        </span>
      ) : null}
      <span className="weekly-spine-open" aria-hidden>
        <IconBook size={13} />
        <Trans>Details</Trans>
      </span>
    </button>
  )
}

/** Up to this width of the section, the picks are covers to swipe. */
const SWIPE_BELOW = 560

/** Whether the stage is as narrow as a phone. By its own width: the layout editor shrinks the section. */
function useSwipes(stage: RefObject<HTMLElement | null>): boolean {
  // The page leaves 20 px on either side of the section, so this is right before anything is measured.
  const [narrow, setNarrow] = useState(() => window.innerWidth <= SWIPE_BELOW + 40)
  useLayoutEffect(() => {
    const el = stage.current
    if (!el) return
    const observer = new ResizeObserver(() => {
      const width = el.offsetWidth
      // No width: a kept page that is out of sight. At once, or a wrong first guess is on screen for a frame.
      if (width > 0) flushSync(() => setNarrow(width <= SWIPE_BELOW))
    })
    observer.observe(el)
    return () => observer.disconnect()
  }, [stage])
  return narrow
}

function WeeklyStage({
  issue,
  seriesIdFor,
  shortlisted,
  onOpen,
}: {
  issue: WeeklyIssue
  seriesIdFor: (item: RecommendationItem) => number | null
  shortlisted: Set<number> | null | undefined
  onOpen: OpenItem
}) {
  const { t } = useLingui()
  const picks = issue.picks
  const [selection, setSelection] = useState<Record<string, number>>({})
  const sel = Math.min(selection[issue.week] ?? 0, picks.length - 1)
  const pick = picks[sel]
  const stage = useRef<HTMLDivElement>(null)
  const swipes = useSwipes(stage)
  const spines = useRef<(HTMLButtonElement | null)[]>([])
  const source = useMemo(() => weeklySource(issue.week), [issue.week])
  const select = (i: number) => setSelection((prev) => ({ ...prev, [issue.week]: i }))
  const open = (i: number) => onOpen(picks[i].item, source)
  const onKeyDown = (e: KeyboardEvent<HTMLButtonElement>, i: number) => {
    const step = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0
    if (!step) return
    const next = i + step
    if (next < 0 || next >= picks.length) return
    e.preventDefault()
    select(next)
    spines.current[next]?.focus()
  }
  const savedCount = shortlisted ? picks.filter((p) => shortlisted.has(Number(p.item.providerId))).length : 0
  const pickedOn = formatDay(issue.week)
  const picksText = plural(picks.length, { one: '# pick', other: '# picks' })
  return (
    <div
      className="weekly-stage"
      ref={stage}
      data-swipe={swipes || undefined}
    >
      {swipes ? (
        <WeeklySwipe
          key={issue.week}
          issue={issue}
          selected={sel}
          onSelect={select}
          seriesIdFor={seriesIdFor}
          shortlisted={shortlisted}
          source={source}
          onOpen={open}
        />
      ) : (
      <div className="weekly-stage-grid">
        <div className="weekly-shelf-wrap" style={{ '--n': picks.length } as CSSProperties}>
          <div className="weekly-shelf" role="group" aria-label={t`Picks for ${formatWeekRange(issue.week, true)}`}>
            {picks.map((p, i) => (
              <Spine
                key={p.item.providerId}
                pick={p}
                index={i}
                selected={i === sel}
                owned={seriesIdFor(p.item) != null}
                saved={shortlisted?.has(Number(p.item.providerId)) ?? false}
                reason={weeklyReasonText(p.reason)}
                onSelect={select}
                onOpen={open}
                onKeyDown={onKeyDown}
                register={(index, el) => (spines.current[index] = el)}
              />
            ))}
          </div>
        </div>
        {pick && (
          <PickInfo key={pick.item.providerId} pick={pick} ownedId={seriesIdFor(pick.item)} source={source} onDetails={() => open(sel)} />
        )}
      </div>
      )}
      <div className="weekly-foot">
        {issue.isCurrent ? (
          <>
            {!swipes && <WeekTicks monday={issue.week} />}
            <span>
              <Trans>New picks every Monday</Trans>
            </span>
          </>
        ) : (
          <span className="weekly-foot-date">
            <IconClock size={13} aria-hidden />
            <Trans>Picked for you on {pickedOn}</Trans>
          </span>
        )}
        <span className="weekly-foot-count">
          {savedCount > 0 ? t`${picksText}, ${savedCount} shortlisted` : picksText}
        </span>
      </div>
    </div>
  )
}

function useWeekFromUrl(setWeek: (week: string | null) => void) {
  const [params, setParams] = useSearchParams()
  const linked = params.get('week')
  useEffect(() => {
    if (!linked) return
    // Only a Monday names a week; anything else is dropped from the address and ignored.
    if (/^\d{4}-\d{2}-\d{2}$/.test(linked) && parseDay(linked).getDay() === 1) setWeek(linked)
    const next = new URLSearchParams(params)
    next.delete('week')
    setParams(next, { replace: true })
  }, [linked, params, setParams, setWeek])
}

/** Discover's Discover Weekly: covers on the left, the chosen pick on the right, the week underneath. A phone swipes. */
export function DiscoverWeeklySection({
  enabled,
  seriesIdFor,
  onOpen,
}: {
  enabled: boolean
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
}) {
  const { data: issue, isLoading, isError, error, refetch, isFetching, week, setWeek } = useSelectedIssue(enabled)
  const { data: shortlisted } = useShortlistIds()
  useWeekFromUrl(setWeek)
  if (!enabled) return null
  if (isLoading) return <WeeklyStageSkeleton />
  // A failed earlier week falls back to this one, so only this week's failure is shown.
  if (!issue && isError && !week) return <WeeklyFailed error={error} onRetry={refetch} retrying={isFetching} />
  if (!issue) return null
  return (
    <section className="weekly" aria-label={issue.isCurrent ? undefined : formatWeekRange(issue.week, true)}>
      <WeeklyHeading issue={issue} onWeek={setWeek} shortlisted={shortlisted} />
      {issue.picks.length > 0 ? (
        <WeeklyStage issue={issue} seriesIdFor={seriesIdFor} shortlisted={shortlisted} onOpen={onOpen} />
      ) : (
        <WeeklyEmpty issue={issue} />
      )}
    </section>
  )
}

function WeeklyFailed({ error, onRetry, retrying }: { error: unknown; onRetry: () => unknown; retrying: boolean }) {
  const { t } = useLingui()
  return (
    <section className="weekly">
      <WeeklyPlainHeading />
      <ListError title={t`Couldn't load this week's picks`} error={error} onRetry={onRetry} retrying={retrying} />
    </section>
  )
}

/** An issue of ordinary length, so the empty stage wraps, and so stands, like the one that replaces it. */
const FILLER_ISSUE: WeeklyIssue = {
  week: '2024-01-01',
  currentWeek: '2024-01-01',
  isCurrent: true,
  nextRefreshUtc: '2024-01-08T00:00:00Z',
  state: 'Ready',
  generatedAtUtc: null,
  earlierWeek: null,
  laterWeek: null,
  picks: Array.from({ length: 5 }, (_, i) => ({
    position: i,
    item: {
      providerId: `filler-${i}`,
      title: 'nnnnnn nnnnn nnnn nnnnn nnnnnn',
      coverUrl: null,
      thumbUrl: null,
      thumbUrlHiDpi: null,
      year: 2024,
      description: 'nnnnnn '.repeat(60),
      status: 'Ongoing',
      rating: 80,
      totalChapters: 100,
      matchedGenres: [],
      matchedTags: [],
      authorMatch: false,
      relationKind: null,
      relatedToTitle: null,
      becauseOfTitle: null,
    },
    type: 'manga',
    authors: ['nnnnnn nnnnnn'],
    genres: ['nnnnnn', 'nnnnnnn', 'nnnnnnnnnn', 'nnnnnnnn'],
    reason: { key: 'feel', term: null, title: 'nnnnnn nnnnn nnnnnn', titleId: null },
  })),
}

/** The stage itself with its content hidden, so the box has the height of the stage at every width. */
function WeeklyStageSkeleton() {
  return (
    <section className="weekly" aria-busy>
      <WeeklyPlainHeading loading />
      <div className="weekly-stage-skeleton" aria-hidden inert>
        <WeeklyStage issue={FILLER_ISSUE} seriesIdFor={() => null} shortlisted={null} onOpen={() => {}} />
      </div>
    </section>
  )
}

function WeeklyPlainHeading({ loading }: { loading?: boolean }) {
  return (
    <div className="section-header weekly-heading">
      <span className="section-header-lead">
        <span className="section-header-icon" aria-hidden>
          <IconCalendar size={21} />
        </span>
        <h2 className="section-header-title">
          <Trans>Discover Weekly</Trans>
        </h2>
        {/* The date's line on a phone. */}
        {loading && (
          <span className="section-header-count" aria-hidden>
            {'\u00a0'}
          </span>
        )}
      </span>
      <span className="section-header-rule" aria-hidden />
      {/* The week controls' slot, which on a phone is a row of its own. */}
      {loading && <div className="section-header-end weekly-heading-end weekly-heading-wait" aria-hidden />}
    </div>
  )
}

/** Cover thumbnails for the layout editor's preview. */
export function useWeeklyPreviewCovers(enabled: boolean): (string | null)[] {
  const { data } = useDiscoverWeekly(null, enabled)
  return (data?.picks ?? []).map((p) => p.item.thumbUrl ?? p.item.coverUrl ?? null)
}
