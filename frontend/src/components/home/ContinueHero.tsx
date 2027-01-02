import { memo, useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { Button, Group, Skeleton } from '@mantine/core'
import { IconBook, IconPlayerTrackNext } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import type { HomeCatchUp, HomeReadingItem } from '../../api/hooks'
import { warmReaderCredits } from '../../api/reader'
import { reduceMotion } from '../../lib/a11yPrefs'
import { fadeInImage } from '../../lib/useImageReveal'
import { coverWaitStyle } from '../../lib/thumbhash'
import { useCoverTint } from '../../lib/coverTint'
import { markOf, marksPending, useLastExit } from '../../lib/reflow'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs } from '../../lib/motion'
import { peekReturn, rememberShown, useReturn } from '../../lib/shownProgress'
import { HeroBackdrop } from '../series/HeroBackdrop'
import { RailSkeleton } from '../ui/RailSkeleton'
import { SectionHeader } from '../ui/SectionHeader'
import { relativeTime } from '../ui/time'
import { CatchUp } from './CatchUp'
import { HoldAll, NextUpFilters, useNextUp } from './NextUpFilters'
import { NextUpList, NextUpListSkeleton } from './NextUpList'
import { fillFrom, ReturnText, useReturnMove } from './returnMove'
import { heroMoment } from './heroMoment'
import { ReadingCardMenu } from './ReadingCardMenu'
import { ReadingRail } from './ReadingRail'
import { serverChapterLabel } from '../../format'
import { IconBrandMark } from '../IconBrandMark'
import { HomeHeroPills, HomeHeroStage, useHomeHeroViews } from './ContinueHeroViews'
import { ProgressBar } from '../ui/ProgressBar'
import { progressLength } from '../ui/progressLength'

/** Where the rest of the section goes: a tray of posters under the hero, or a list in a card beside it. */
export type HeroQueue = 'tray' | 'beside'

/**
 * The lead for Home's Continue reading: one hero card for the series in focus, and a Next up strip
 * of posters for the rest of the section in a tray joined to the card's foot, so the two read as
 * one object rather than a hero and one more rail. Each poster opens its chapter in the reader,
 * like every other reading card.
 *
 * The backdrop is `HeroBackdrop`, the same recipe the series page and Discover use.
 */
function accentStyle(item: HomeReadingItem): CSSProperties | undefined {
  return item.coverAccent ? ({ '--series-accent': item.coverAccent } as CSSProperties) : undefined
}

// Memoized: Home re-renders on every library refresh, and the hero's props rarely change with it.
export const ContinueHero = memo(function ContinueHero({
  items,
  catchUp,
  glance,
  queue = 'tray',
}: {
  items: HomeReadingItem[]
  catchUp?: HomeCatchUp | null
  /**
   * Home's glance (`ReadingWeeks`). Rendered twice and placed by width (see `.continue-glance-below`
   * in theme.css): inside the hero as a column on its right when wide or a row under the actions on a
   * phone, and as a raised card under the lead in between.
   */
  glance?: ReactNode
  queue?: HeroQueue
}) {
  const lead = items[0]
  const rest = useMemo(() => items.slice(1), [items])
  const next = useNextUp(rest)
  const trayRef = useRef<HTMLDivElement>(null)
  // The other filter's row starts at its first card.
  useLayoutEffect(() => {
    trayRef.current?.querySelector('.discover-rail')?.scrollTo({ left: 0 })
  }, [next.filter])
  const { t } = useLingui()
  useCoverTint(lead?.coverUrl)
  const showRest = useLastExit(rest.length)
  if (!lead) return null

  const filters = next.filtered ? <NextUpFilters next={next} /> : undefined
  const leftOnly = next.filter === 'left'
  // Next up holds it, and with one series left there is no Next up.
  const alone = showRest ? undefined : <CatchUp catchUp={catchUp} />
  const lane =
    queue === 'beside' ? (
      <div className="continue-lead" data-queue="beside" data-solo={!showRest || undefined}>
        <ContinueHeroCard item={lead} next={rest[0]?.seriesId} catchUp={alone} glance={glance} />
        {showRest && (
          <NextUpList
            items={next.shown}
            filters={filters}
            action={<CatchUp catchUp={catchUp} />}
            foot={leftOnly && <HoldAll items={next.shown} className="next-up-hold" />}
          />
        )}
      </div>
    ) : (
      <div className="continue-lead">
        <ContinueHeroCard item={lead} next={rest[0]?.seriesId} catchUp={alone} glance={glance} />
        {showRest && (
          <div ref={trayRef} className="continue-tray">
            <SectionHeader
              icon={IconPlayerTrackNext}
              title={t`Next up`}
              count={filters ? undefined : rest.length || undefined}
              aside={filters}
              action={
                <>
                  {leftOnly && <HoldAll items={next.shown} className="next-up-hold-head" />}
                  <CatchUp catchUp={catchUp} />
                </>
              }
            />
            <ReadingRail items={next.shown} ago={leftOnly} />
            {/* A phone has no room for it in the heading. One of the two is hidden by width. */}
            {leftOnly && <HoldAll items={next.shown} className="next-up-hold" />}
          </div>
        )}
      </div>
    )

  return (
    <div className="continue-section" data-queue={queue}>
      {lane}
      {glance && <div className="continue-glance-below">{glance}</div>}
    </div>
  )
})

/**
 * Continue reading with nothing to continue: the same card, with an empty cover slot where the poster
 * goes, so the glance keeps its place in the hero instead of standing alone above a loose line of text.
 */
export function ContinueHeroEmpty({ tracking, glance }: { tracking: boolean; glance?: ReactNode }) {
  // The last one was just removed, and the focus with it.
  const titleRef = useRef<HTMLHeadingElement>(null)
  useEffect(() => {
    if (!marksPending('leave')) return
    const timer = window.setTimeout(() => {
      if (document.activeElement === document.body) titleRef.current?.focus({ preventScroll: true })
    }, 50)
    return () => window.clearTimeout(timer)
  }, [])
  return (
    <div className="continue-section">
      <div className="continue-lead">
        <div className="continue-hero" data-empty data-glance={glance ? '' : undefined}>
          <div className="continue-hero-body">
            <div className="continue-hero-poster" aria-hidden>
              <IconBrandMark mood="asleep" size={72} />
            </div>
            <div className="continue-hero-copy">
              <h2 ref={titleRef} tabIndex={-1} className="continue-hero-title">
                <Trans>Nothing to pick up right now</Trans>
              </h2>
              <p className="continue-hero-note">
                {tracking ? (
                  <Trans>The next chapter of a series you've started shows up here.</Trans>
                ) : (
                  <Trans>
                    Open any chapter in the built-in reader, or connect Kavita, and Maki starts tracking
                    where you are.
                  </Trans>
                )}
              </p>
              <div className="continue-hero-actions">
                <Button component={Link} to="/library">
                  <Trans>Browse library</Trans>
                </Button>
              </div>
            </div>
            {glance}
          </div>
        </div>
      </div>
      {glance && <div className="continue-glance-below">{glance}</div>}
    </div>
  )
}

/**
 * Continue reading's shape while it loads, built from the same classes so the page holds still
 * when the hero lands: two rail-sized skeletons in its place let everything under them jump by
 * several hundred pixels.
 */
export function ContinueHeroSkeleton({ queue = 'tray' }: { queue?: HeroQueue }) {
  return (
    <div className="continue-section" data-queue={queue} aria-hidden>
      <div className="continue-lead" data-queue={queue === 'beside' ? 'beside' : undefined}>
        <div className="continue-hero">
          <div className="continue-hero-body">
            <div className="continue-hero-poster">
              <Skeleton w="100%" h="100%" radius={0} />
            </div>
            <div className="continue-hero-copy">
              <Skeleton h={14} w={118} mb={8} />
              <Skeleton h={44} w="64%" radius="sm" />
              <div className="continue-hero-when">
                <Skeleton h={14} w={132} />
              </div>
              <Group gap="xs" mt={14}>
                <Skeleton h={18} w={96} />
                <Skeleton h={14} w={76} />
              </Group>
              <Skeleton h={6} w="min(440px, 100%)" mt={10} radius="xl" />
              <div className="continue-hero-unread continue-hero-skeleton-slot">
                <Skeleton h={26} w={84} radius="md" />
              </div>
              <div className="continue-hero-actions">
                <Skeleton h={36} w={116} radius="md" />
                <Skeleton h={36} w={116} radius="md" />
                <Skeleton h={36} w={36} radius="md" />
              </div>
            </div>
          </div>
        </div>
        {queue === 'beside' ? (
          <NextUpListSkeleton />
        ) : (
          <div className="continue-tray">
            <div className="section-header">
              <Skeleton h={14} w={92} />
            </div>
            <RailSkeleton flush />
          </div>
        )}
      </div>
    </div>
  )
}

interface PosterLayerState {
  shown: string | null
  prev: string | null
  entering: boolean
}

/** "Ch. 38" for a numbered chapter or volume, or null for one known only by its own title, which can be any length. */
function shortChapterLabel(label: string | null | undefined): string | null {
  return label && /^(?:Ch|Vol)\.\s*\d/.test(label) ? serverChapterLabel(label, false) : null
}

const ContinueHeroCard = memo(function ContinueHeroCard({
  item,
  next,
  catchUp,
  glance,
}: {
  item: HomeReadingItem
  /** The series after it, which takes over when this one is removed. */
  next?: number
  /** "Catch up", while there is no Next up to hold it. */
  catchUp?: ReactNode
  glance?: ReactNode
}) {
  const { t } = useLingui()
  // The lead is the likeliest next read, so its credit page search starts now.
  useEffect(() => warmReaderCredits(item.chapterId), [item.chapterId])

  const [posterLayer, setPosterLayer] = useState<PosterLayerState>(() => ({
    shown: item.coverUrl,
    prev: null,
    entering: false,
  }))
  const posterFadeMs = pacedMs(DUR.slow)

  useEffect(() => {
    if (item.coverUrl === posterLayer.shown) return
    if (!item.coverUrl || reduceMotion()) {
      setPosterLayer({ shown: item.coverUrl, prev: null, entering: false })
      return
    }
    let cancelled = false
    const commit = () => {
      if (cancelled) return
      setPosterLayer((cur) =>
        cur.shown === item.coverUrl
          ? cur
          : { shown: item.coverUrl, prev: cur.shown, entering: cur.shown !== null },
      )
    }
    const img = new Image()
    img.src = item.coverUrl
    if (img.complete) {
      commit()
    } else {
      img.onload = commit
      img.onerror = commit
    }
    return () => {
      cancelled = true
      img.onload = null
      img.onerror = null
    }
  }, [item.coverUrl, posterLayer.shown])

  useEffect(() => {
    if (!posterLayer.entering || !posterLayer.prev) return
    const timer = window.setTimeout(() => {
      setPosterLayer((cur) => (cur.entering ? { shown: cur.shown, prev: null, entering: false } : cur))
    }, posterFadeMs + 60)
    return () => window.clearTimeout(timer)
  }, [posterLayer.entering, posterLayer.prev, posterLayer.shown, posterFadeMs])

  const back = useReturn(item.seriesId, true)
  const copyRef = useRef<HTMLDivElement>(null)
  const prevLeadKeyRef = useRef<string | null>(null)
  const leadKey = `${item.seriesId}:${item.chapterId}`
  useLayoutEffect(() => {
    const prev = prevLeadKeyRef.current
    prevLeadKeyRef.current = leadKey
    if (prev === null || prev === leadKey || reduceMotion()) return
    // Read on in the same series: only what changed moves (`useReturnMove`).
    if (prev.startsWith(`${item.seriesId}:`) && (back ?? peekReturn(item.seriesId, true))) return
    const copy = copyRef.current
    if (!copy) return
    // On phone widths `.continue-hero-copy` uses `display: contents`, so animate its direct children there.
    const targets: HTMLElement[] =
      getComputedStyle(copy).display === 'contents'
        ? Array.from(copy.children).filter((el): el is HTMLElement => el instanceof HTMLElement)
        : [copy]
    const anims: Animation[] = []
    for (const el of targets) {
      if (!el.animate) continue
      for (const running of el.getAnimations()) running.cancel()
      anims.push(
        el.animate(
          [
            { opacity: 0, offset: 0, easing: EASE_MOVE_CSS },
            { transform: `translateY(${MOVE.rise}px)`, offset: 0, easing: EASE_CSS },
            { opacity: 1, transform: 'none' },
          ],
          { duration: pacedMs(DUR.medium), fill: 'backwards' },
        ),
      )
    }
    return () => {
      for (const a of anims) a.cancel()
    }
  }, [leadKey, item.seriesId, back])

  // The menu the last lead was removed from went with it, so the focus goes to the new one's.
  const heroRef = useRef<HTMLDivElement>(null)
  const leadRef = useRef(item.seriesId)
  useEffect(() => {
    const before = leadRef.current
    leadRef.current = item.seriesId
    if (before === item.seriesId || markOf(`series:${before}`)?.kind !== 'leave') return
    const timer = window.setTimeout(() => {
      if (document.activeElement !== document.body) return
      heroRef.current?.querySelector<HTMLElement>('.continue-hero-menu')?.focus({ preventScroll: true })
    }, 50)
    return () => window.clearTimeout(timer)
  }, [item.seriesId])

  // Kavita-imported rows carry no slice length, so there is no honest fraction to draw.
  const moment = heroMoment(item)
  const started = moment === 'resume'
  const hasProgress = started && item.pageCount > 0
  const lastRead = relativeTime(item.lastReadAt, 'narrow')
  const { seriesTitle, pageCount } = item
  const chapterLabel = serverChapterLabel(item.chapterLabel)
  const shortLabel = shortChapterLabel(item.chapterLabel)
  const previousLabel = moment === 'away' && item.previousChapterId ? shortChapterLabel(item.previousChapterLabel) : null
  const pageNumber = item.page + 1
  const views = useHomeHeroViews(item)

  const { chapterId, page, unreadChapters } = item
  useEffect(() => {
    rememberShown(item.seriesId, { read: 0, readable: unreadChapters, nextChapterId: chapterId, page }, true)
  }, [item.seriesId, chapterId, page, unreadChapters])
  const shownPart = hasProgress ? progressLength(pageNumber, pageCount) : 0
  useReturnMove(item.seriesId, shownPart, (from) =>
    fillFrom(heroRef.current?.querySelector('.continue-hero-bar'), from, shownPart),
  )

  return (
    <div
      ref={heroRef}
      className={item.coverAccent ? 'continue-hero has-accent' : 'continue-hero'}
      style={accentStyle(item)}
      data-glance={glance ? '' : undefined}
      data-home-panel={views.panel !== 'none' ? views.panel : undefined}
    >
      <HeroBackdrop coverUrl={item.coverUrl} fullCover />

      <div className="continue-hero-body">
        <Link
          to={`/read/${item.chapterId}`}
          className="continue-hero-poster"
          data-series-cover={item.seriesId}
          style={coverWaitStyle(posterLayer.shown)}
          aria-label={
            started
              ? t`Resume ${seriesTitle}, ${chapterLabel}`
              : t`Start ${seriesTitle}, ${chapterLabel}`
          }
        >
          {posterLayer.prev && (
            <img src={posterLayer.prev} alt="" decoding="async" aria-hidden className="continue-hero-poster-prev" />
          )}
          {posterLayer.shown ? (
            <img
              {...fadeInImage}
              key={posterLayer.shown}
              src={posterLayer.shown}
              alt=""
              decoding="async"
              fetchPriority="high"
              className={posterLayer.entering ? 'continue-hero-poster-entering' : undefined}
              style={posterLayer.entering ? { animationDuration: `${posterFadeMs}ms` } : undefined}
            />
          ) : (
            <span className="continue-hero-placeholder">{seriesTitle}</span>
          )}
        </Link>

        <div ref={copyRef} className="continue-hero-copy">
          <div className="continue-hero-label">
            {moment === 'resume' ? (
              <Trans>Continue reading</Trans>
            ) : moment === 'new' ? (
              <Trans>New chapter</Trans>
            ) : moment === 'away' ? (
              <Trans>Pick it up again</Trans>
            ) : (
              <Trans>Next chapter</Trans>
            )}
          </div>

          <h2 className="continue-hero-title">
            <Link to={`/series/${item.seriesId}`}>{seriesTitle}</Link>
          </h2>

          {lastRead && (
            <div className="continue-hero-when">
              <Trans>Last read {lastRead}</Trans>
            </div>
          )}

          <div className="continue-hero-chapter">
            <span>
              <ReturnText seriesId={item.seriesId} text={chapterLabel} />
            </span>
            {hasProgress && (
              <span className="continue-hero-pages">
                <ReturnText seriesId={item.seriesId} text={t`Page ${pageNumber} of ${pageCount}`} />
              </span>
            )}
          </div>

          {hasProgress && (
            <ProgressBar kind="read" value={pageNumber} max={pageCount} size={6} className="continue-hero-bar" />
          )}

          <HomeHeroPills views={views} />

          <div className="continue-hero-actions">
            <Button component={Link} to={`/read/${item.chapterId}`} leftSection={<IconBook size={16} />}>
              {started ? (
                <Trans>Resume</Trans>
              ) : shortLabel ? (
                <>
                  {/* One of the two is hidden by width. */}
                  <span className="continue-hero-start-long">
                    <Trans>Start chapter</Trans>
                  </span>
                  <span className="continue-hero-start-short">
                    <Trans>Start {shortLabel}</Trans>
                  </span>
                </>
              ) : (
                <Trans>Start chapter</Trans>
              )}
            </Button>
            <div className="continue-hero-actions-rest">
              {previousLabel ? (
                <Button component={Link} to={`/read/${item.previousChapterId}`} variant="default">
                  <Trans>Reread {previousLabel}</Trans>
                </Button>
              ) : (
                <Button component={Link} to={`/series/${item.seriesId}`} variant="default">
                  <Trans>Open series</Trans>
                </Button>
              )}
              <ReadingCardMenu key={item.seriesId} item={item} next={next} className="continue-hero-menu" variant="default" size={36} />
            </div>
            {catchUp}
          </div>
        </div>
        <HomeHeroStage views={views} />
        {/* Last in the DOM so Resume stays the first tab stop; the grid places it. */}
        {glance}
      </div>
    </div>
  )
})
