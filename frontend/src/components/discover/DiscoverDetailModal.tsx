import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties } from 'react'
import { ActionIcon, Box, Button, CloseButton, Divider, Group, Skeleton, Spoiler, Stack, Text, Title } from '@mantine/core'
import {
  IconArrowDown,
  IconClock,
  IconIntersect,
  IconFileText,
  IconStarFilled,
  IconTrendingDown,
  IconTrendingUp,
} from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import {
  useCatalogueReviews,
  useReadingBehaviour,
  useRecommendationDetail,
  useSeriesIdLookup,
  type RecommendationItem,
} from '../../api/hooks'
import type { RootFolder } from '../../api/types'
import { formatFixedDecimal } from '../../format'
import { AnimeCoverageBar } from '../AnimeCoverageBar'
import { AnimeResumeCallout } from '../series/AnimeResumeCallout'
import { HeroBackdrop } from '../series/HeroBackdrop'
import { heroCoverUrl, preferWebpCover } from '../../lib/coverSrcSet'
import { thumbHashStyle } from '../../lib/thumbhash'
import { useImageReveal } from '../../lib/useImageReveal'
import { appHistory, coverFlightDue } from '../../lib/pageTransition'
import { useSharperCover } from '../../lib/useSharperCover'
import { growInto, pressedCover, shrinkInto, type PressedCover } from '../../lib/windowGrow'
import { HeroChips } from '../series/HeroChips'
import { HeroLength } from './HeroLength'
import { engineReason } from '../ui/DiscoverRail'
import { ScoredSiteChips } from '../ScoredSiteChips'
import {
  seriesStatusVisual,
  statusToken,
} from '../ui/status'
import { Modal } from '../ui/Modal'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { DiscoverGlance } from './DiscoverGlance'
import { DiscoverLibraryRail } from './DiscoverLibraryRail'
import { useAddToLibrary } from './useAddToLibrary'
import { useGlanceColumn } from './useGlanceColumn'
import { DiscoverReviews } from './DiscoverReviews'
import { ScoreFigure, scoreWord } from './ScoreFigure'
import { RecommendationFeedbackMenu } from './RecommendationFeedbackMenu'
import { PreviewChapterButton } from './PreviewChapterButton'
import { ShortlistButton, ShortlistNote } from './ShortlistButton'
import { OTHER_SOURCE, WHERE_NEXT_SOURCE, useIsShortlisted, type ShortlistSource } from '../../api/shortlist'
import { useRabbitHole, type HopLens } from '../../api/rabbitHole'
import { WhereNext, type LensChoice } from './WhereNext'
import { hopReason } from './hopLens'
import { TrailBar, TrailBarBack, TrailBarStops, type TrailActions } from './RabbitHoleTrail'
import {
  firstStop,
  goTo,
  hop,
  startOver,
  startTrail,
  visitedIds,
  type Trail,
} from './hopTrail'
import { SeriesPreviewReader } from './SeriesPreviewReader'
import { DiscoverTags } from './DiscoverTags'
import { DiceIcon } from '../LuckyButton'
import { prefersReducedMotion, useDiceTumble } from '../../lib/lucky'
import { reduceMotion } from '../../lib/a11yPrefs'
import { CINEMATIC, DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs, stepX } from '../../lib/motion'
import { cleanSynopsis } from '../../lib/synopsis'
import { useGlossaryOptions } from '../../lib/glossary/useGlossary'
import { GlossaryText } from '../glossary/Glossary'
import { keyboardFocus } from '../glossary/glossName'
import { useLabel } from '../../i18n-context'
import { GENRE_LABELS, TYPE_LABELS } from '../CatalogueFilters'
import { MetaList } from '../ui/MetaList'
import { TagChips } from '../ui/TagChip'
import { useModalHistory } from '../../lib/useModalHistory'
import { Tooltip } from '../ui/Tooltip'
import { useMediaQuery } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { weeklyReasonFor } from '../../api/discoverWeekly'
import { GlossedChip } from './GlossedChip'
import { WhyThisPick } from './WhyThisPick'
import { whyParts } from './whyParts'

/** The collapsed bar's height; also how far above the top edge the add card must go to bring it in. */
const BAR_HEIGHT = 64

/** On desktop `.discover-scroll` scrolls; on a phone it lets go and an outer modal container scrolls. */
function scrollContainerFor(el: HTMLElement | null): HTMLElement | null {
  let root: HTMLElement | null = el
  while (root && !/(auto|scroll)/.test(getComputedStyle(root).overflowY)) root = root.parentElement
  return root ?? el
}

export function DiscoverDetailModal({
  item: requestedItem,
  inLibrarySeriesId: openedInLibrary,
  rootFolders,
  onClose,
  feedbackContext,
  onReroll,
  savedFrom: openedFrom,
  trailOrigin,
}: {
  /** The card that was clicked; null closes the modal. Used for an instant header while detail loads. */
  item: RecommendationItem | null
  /** Library series id if already owned (enables "View in library"); null/undefined otherwise. */
  inLibrarySeriesId: number | null | undefined
  rootFolders: RootFolder[] | undefined
  onClose: () => void
  /** Set by recommendation surfaces, so an add from here is recorded as a recommended pick. */
  feedbackContext?: { surface: string }
  /** Shows a dice beside the close button that swaps in another random pick. */
  onReroll?: () => void
  /** Where the card was opened from, kept with the title when it is shortlisted. Saves as "other" without it. */
  savedFrom?: ShortlistSource
  /**
   * The reader's own series the card was opened from (the series page's "More like this"). It is
   * the trail's first stop, ringed as theirs, and going back to it closes the modal.
   */
  trailOrigin?: RecommendationItem | null
}) {
  // Kept through the close transition, so the card does not empty while it fades out, then cleared
  // on exit so a closed modal does not hold onto the last series. Each open counts as a new one,
  // so reopening the same series starts its trail again.
  const [keptItem, setKeptItem] = useState(requestedItem)
  if (requestedItem !== null && requestedItem !== keptItem) setKeptItem(requestedItem)
  const openedItem = requestedItem ?? keptItem
  const isOpen = requestedItem !== null
  const isOpenRef = useRef(isOpen)
  isOpenRef.current = isOpen
  const [openCount, setOpenCount] = useState(0)
  const [countedOpen, setCountedOpen] = useState(isOpen)
  if (countedOpen !== isOpen) {
    setCountedOpen(isOpen)
    if (isOpen) setOpenCount((n) => n + 1)
  }
  // The trail of hops from "Where next". It starts again whenever the parent opens another series
  // (a new card, or the dice), and the series shown is always the trail's current stop.
  const startKey = openedItem ? `${openCount}|${openedItem.providerId}|${trailOrigin?.providerId ?? ''}` : null
  const [trailKey, setTrailKey] = useState(startKey)
  const [trailState, setTrail] = useState<Trail | null>(() =>
    openedItem ? startTrail(openedItem, trailOrigin, openedFrom) : null,
  )
  const [lens, setLens] = useState<LensChoice>('mixed')
  // Which control's trail panel is open: the band's count or the collapsed bar's stop count.
  const [panel, setPanel] = useState<'band' | 'bar' | null>(null)
  // "Where next" is asked for once the reader nears it or jumps to it, not on every open.
  const [whereNextWanted, setWhereNextWanted] = useState(false)
  if (trailKey !== startKey) {
    setTrailKey(startKey)
    setTrail(openedItem ? startTrail(openedItem, trailOrigin, openedFrom) : null)
    setLens('mixed')
    setPanel(null)
    setWhereNextWanted(false)
  }
  const trail =
    trailKey === startKey ? trailState : openedItem ? startTrail(openedItem, trailOrigin, openedFrom) : null
  const first = trail ? firstStop(trail) : 0
  const stop = trail?.stops[trail.at] ?? null
  const item = openedItem ? (stop?.item ?? openedItem) : null
  const onOpenedStop = !trail || trail.at === first
  const seriesIdFor = useSeriesIdLookup()
  const inLibrarySeriesId = onOpenedStop ? openedInLibrary : item ? seriesIdFor(item) : null
  const savedFrom = onOpenedStop ? openedFrom : WHERE_NEXT_SOURCE
  const trailing = trail != null && trail.stops.length > 1
  const hopped = trail != null && (trail.stops.length > first + 1 || trail.seen.length > 0)

  const trailRef = useRef(trail)
  trailRef.current = trail
  const navDirRef = useRef<'forward' | 'back' | 'swap' | null>(null)
  const posterRef = useRef<HTMLImageElement | null>(null)
  const barPosterRef = useRef<HTMLImageElement | null>(null)
  // Keyed on the title, not the URL: the detail's full-size cover replaces the first one in place.
  const posterReveal = useImageReveal(item?.providerId, false, posterRef)
  const heroRowRef = useRef<HTMLDivElement | null>(null)
  const bodyRef = useRef<HTMLDivElement | null>(null)
  const actionColRef = useRef<HTMLDivElement | null>(null)
  const prevShownIdRef = useRef<string | null>(null)

  const actions: TrailActions = {
    goTo: (index) => {
      const current = trailRef.current
      if (current) navDirRef.current = index < current.at ? 'back' : index > current.at ? 'forward' : null
      setTrail((t) => (t ? goTo(t, index) : t))
    },
    hopTo: (next) => {
      navDirRef.current = 'forward'
      setTrail((t) => (t ? hop(t, next) : t))
    },
    startOver: () => {
      navDirRef.current = 'back'
      setTrail((t) => (t ? startOver(t) : t))
    },
    closeToOrigin: onClose,
  }
  const back = () => {
    const current = trailRef.current
    if (!current || current.at === 0) return
    if (current.stops[current.at - 1]?.origin) onClose()
    else actions.goTo(current.at - 1)
  }
  const onHop = (picked: RecommendationItem, from: HopLens) => {
    // The picks on screen while the next stop loads are the previous stop's.
    if (rabbit.isPlaceholderData) return
    const answered = rabbit.data
    navDirRef.current = 'forward'
    setPanel(null)
    setTrail((t) => {
      if (!t) return t
      // The stop whose lanes the pick came from, named by its own title.
      const source = t.stops[t.at]
      const sourceTitle =
        source.item.title || (detail?.providerId === source.item.providerId ? detail.title : '') || null
      return hop(t, {
        item: picked,
        lens: from,
        from: sourceTitle,
        author: from === 'author' ? (answered?.author ?? null) : null,
      })
    })
  }

  const shortlisted = useIsShortlisted(item?.providerId ?? '')
  useModalHistory(isOpen, onClose, {
    canStepBack: trail != null && trail.at > first,
    stepBack: () => {
      const current = trailRef.current
      if (!current || current.at <= firstStop(current)) return false
      actions.goTo(current.at - 1)
      return current.at - 1 > firstStop(current)
    },
  })
  const rabbit = useRabbitHole(item?.providerId ?? null, trail ? visitedIds(trail) : [], whereNextWanted && isOpen)
  const whereNextRef = useRef<HTMLElement>(null)
  // Known to have nothing for this stop, so the jump to it goes.
  const whereNextEmpty = rabbit.isSuccess && !rabbit.isPlaceholderData && rabbit.data.lanes.length === 0
  const jumpToWhereNext = () => {
    setWhereNextWanted(true)
    whereNextRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' })
  }
  const { data: detail, isLoading, isError, refetch } = useRecommendationDetail(item?.providerId ?? null, true, isOpen)
  // Started here so the external review sites are asked while the detail is still loading.
  const reviews = useCatalogueReviews(item?.providerId ?? null, isOpen)
  const { scope: diceScope, tumble } = useDiceTumble()
  const rerolling = useRef(false)
  const rerollTimer = useRef<number | undefined>(undefined)
  const open = isOpen
  const [previewFor, setPreviewFor] = useState<string | null>(null)
  // Leaving the series (closing by Back, a hop, a reroll) releases its preview job, so coming back to
  // it must not open the reader again on its own. Closed, this stays mounted with no item.
  if (previewFor !== null && previewFor !== item?.providerId) setPreviewFor(null)
  const previewing = previewFor != null && previewFor === item?.providerId

  // The band scrolls away with the body, and once the add card has gone under the top edge a slim
  // bar slides in with the title and the add button, so the one thing to do stays in reach.
  const [scroller, setScroller] = useState<HTMLDivElement | null>(null)
  // Observed only until "Where next" first comes within a screen of view, in whichever ancestor
  // scrolls (the card on desktop, the whole modal on a phone).
  useEffect(() => {
    const section = whereNextRef.current
    if (whereNextWanted || !scroller || !section) return
    let root: HTMLElement | null = section.parentElement
    while (root && !/(auto|scroll)/.test(getComputedStyle(root).overflowY)) root = root.parentElement
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) setWhereNextWanted(true)
      },
      { root, rootMargin: '600px' },
    )
    observer.observe(section)
    return () => observer.disconnect()
  }, [whereNextWanted, scroller, item?.providerId])
  const [actionCard, setActionCard] = useState<HTMLDivElement | null>(null)
  const [barSlot, setBarSlot] = useState<HTMLDivElement | null>(null)
  const [barShown, setBarShown] = useState(false)
  const suppressBarUntilRef = useRef(0)
  useEffect(() => {
    if (!scroller || !actionCard) return
    const root = scrollContainerFor(scroller)
    const observer = new IntersectionObserver(
      ([entry]) => {
        const top = entry.rootBounds?.top ?? 0
        const shouldShow = !entry.isIntersecting && entry.boundingClientRect.bottom <= top + 1
        if (shouldShow && performance.now() < suppressBarUntilRef.current) return
        setBarShown(shouldShow)
      },
      { root, rootMargin: `-${BAR_HEIGHT}px 0px 0px 0px` },
    )
    observer.observe(actionCard)
    return () => observer.disconnect()
  }, [scroller, actionCard])

  // On desktop the add card's deeper pages hang over the body instead of stretching the band: the
  // band keeps the height of the card's first page, and the body grows enough to scroll to the rest.
  const [cardDeep, setCardDeep] = useState(false)
  const [cardRest, setCardRest] = useState<number>()
  const [cardOverhang, setCardOverhang] = useState(0)
  const cardRestRef = useRef<number | undefined>(undefined)
  // Refs as well as state: the card starts growing in the same frame the page changes, before a
  // re-render could reach the observer below.
  const cardDeepRef = useRef(false)
  const cardSettling = useRef(false)
  const onCardDeep = useCallback((deep: boolean) => {
    // Back on the first page the card is still easing down to its height, so the band waits for it
    // to stop rather than following it down.
    if (cardDeepRef.current && !deep) cardSettling.current = true
    cardDeepRef.current = deep
    setCardDeep(deep)
  }, [])
  useEffect(() => {
    if (!actionCard) return
    let timer: number | undefined
    const rest = (height: number) => {
      cardRestRef.current = height
      setCardRest(height)
      setCardOverhang(0)
    }
    const observer = new ResizeObserver(() => {
      const height = actionCard.offsetHeight
      if (cardDeepRef.current) {
        setCardOverhang(Math.max(0, height - (cardRestRef.current ?? height)))
      } else if (!cardSettling.current) {
        rest(height)
      } else {
        window.clearTimeout(timer)
        timer = window.setTimeout(() => {
          cardSettling.current = false
          rest(actionCard.offsetHeight)
        }, 80)
      }
    })
    observer.observe(actionCard)
    return () => {
      observer.disconnect()
      window.clearTimeout(timer)
    }
  }, [actionCard])
  // A hop, trail jump or reroll swaps the series in place: ease back to the band and give the
  // poster and body a subtle directional glide rather than a hard snap.
  const shownId = item?.providerId ?? null
  useLayoutEffect(() => {
    const prev = prevShownIdRef.current
    prevShownIdRef.current = shownId
    if (!shownId) {
      navDirRef.current = null
      return
    }
    const swappedInPlace = prev !== null && prev !== shownId
    const dir = navDirRef.current ?? (swappedInPlace ? 'swap' : null)
    navDirRef.current = null
    const scrollTarget = scrollContainerFor(scroller)
    if (!swappedInPlace) {
      suppressBarUntilRef.current = 0
      scrollTarget?.scrollTo({ top: 0 })
      setBarShown(false)
      return
    }
    const smooth = !reduceMotion()
    suppressBarUntilRef.current = smooth ? performance.now() + 500 : 0
    scrollTarget?.scrollTo({ top: 0, behavior: smooth ? 'smooth' : 'auto' })
    setBarShown(false)
    if (reduceMotion() || !dir) return
    const offset = dir === 'swap' ? `translateY(${MOVE.rise}px)` : `translateX(${stepX(dir === 'back')}px)`
    const duration = pacedMs(dir === 'swap' ? DUR.medium : DUR.slide)
    const animations: Animation[] = []
    for (const el of [heroRowRef.current, bodyRef.current]) {
      if (!el?.animate) continue
      for (const a of el.getAnimations()) a.cancel()
      animations.push(
        el.animate(
          [
            { opacity: 0.2, offset: 0, easing: EASE_MOVE_CSS },
            { transform: offset, offset: 0, easing: EASE_CSS },
            { opacity: 1, transform: 'none' },
          ],
          { duration },
        ),
      )
    }
    return () => {
      for (const a of animations) a.cancel()
    }
  }, [shownId, scroller])

  // The cover that was pressed grows into the poster, and closing sends it back to its card, unless
  // another title was opened in here since.
  const [grown, setGrown] = useState<{ id: string; opening: number; path: string; cover: PressedCover } | null>(null)
  useLayoutEffect(() => {
    const pressed = isOpen && openedItem ? pressedCover(openedItem) : null
    if (isOpen) {
      setGrown(
        pressed && openedItem
          ? { id: openedItem.providerId, opening: openCount, path: appHistory.location.pathname, cover: pressed }
          : null,
      )
    }
    // Only the press that opens the window counts, not the dice or a hop inside it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, openCount])
  useLayoutEffect(() => {
    const poster = posterRef.current
    const frame = poster?.closest<HTMLElement>('.mantine-Modal-content')
    if (!isOpen || grown?.opening !== openCount || !scroller || !poster || !frame) return
    const words = [heroRowRef.current?.querySelector('.hero-column') ?? null, actionColRef.current, bodyRef.current]
    return growInto({ cover: grown.cover, poster, frame, words })
  }, [isOpen, openCount, grown, scroller])
  const closeState = useRef({ grown, home: false })
  useLayoutEffect(() => {
    if (isOpen) {
      closeState.current = { grown, home: !hopped && grown?.id === shownId }
      return
    }
    const { grown: from, home } = closeState.current
    closeState.current = { grown: null, home: false }
    // Closed because the page changes: that flight is lib/pageTransition's, or nobody's.
    if (!from || !home || !posterRef.current || coverFlightDue() || appHistory.location.pathname !== from.path) return
    shrinkInto(from.cover, posterRef.current)
  }, [isOpen, grown, hopped, shownId])
  useEffect(() => {
    if (open) return
    window.clearTimeout(rerollTimer.current)
    rerolling.current = false
  }, [open])
  useEffect(() => () => window.clearTimeout(rerollTimer.current), [])
  const reroll = () => {
    if (!onReroll || rerolling.current) return
    if (prefersReducedMotion()) {
      navDirRef.current = 'swap'
      onReroll()
      return
    }
    rerolling.current = true
    void tumble()
    rerollTimer.current = window.setTimeout(() => {
      rerolling.current = false
      navDirRef.current = 'swap'
      onReroll()
    }, pacedMs(CINEMATIC.dice))
  }

  const title = detail?.title ?? item?.title ?? ''
  // A modal opened from a link starts from a bare id, so the trail's first stop learns its title and
  // cover once the detail is in.
  const detailId = detail?.providerId
  useEffect(() => {
    if (!detail || !detailId) return
    setTrail((t) => {
      if (!t) return t
      const index = t.stops.findIndex((s) => s.item.providerId === detailId && (!s.item.title || !s.item.coverUrl))
      if (index < 0) return t
      const stops = [...t.stops]
      const was = stops[index].item
      stops[index] = {
        ...stops[index],
        item: { ...was, title: was.title || detail.title, coverUrl: was.coverUrl ?? detail.coverUrl },
      }
      return { ...t, stops }
    })
  }, [detail, detailId])
  // The card's 334x500 thumbnail stands in until the detail row's full-size art arrives: it is
  // already in the browser's image cache, so the modal opens with a cover rather than a hole.
  // Opened from a cover on the page, that very picture comes first.
  const cover = useSharperCover(
    grown && grown.id === shownId ? grown.cover.src : null,
    preferWebpCover(detail?.coverUrl) ?? (item ? heroCoverUrl(item) : null),
  )

  // Every one of these is on the card's own row as well as the detail response, so the band is
  // complete from the first frame and the detail request fills in rather than rearranges.
  const renderLabel = useLabel()
  const { t } = useLingui()
  const status = seriesStatusVisual(detail?.status ?? item?.status ?? '')
  const score = detail?.rating ?? item?.rating ?? null
  const scoreWordLabel = score != null ? scoreWord(score) : null
  const scoreWordShown = scoreWordLabel ? renderLabel(scoreWordLabel) : null
  const year = detail?.year ?? item?.year ?? null
  const chapters = detail?.totalChapters ?? item?.totalChapters ?? null
  // Only ever set on a series that has finished a volume run, so an ongoing web series never
  // reads "in 0 volumes".
  const volumes = detail?.finalVolume ?? null
  // The reader's own median, so the estimate is theirs rather than a site average. Null until the
  // native reader has timed enough chapters, and then the figure stays out rather than guessing.
  const { data: behaviour } = useReadingBehaviour(0, isOpen)
  // After the requests above, so they still go first.
  const add = useAddToLibrary(item, detail, {
    inLibrarySeriesId,
    rootFolders,
    addedFrom: feedbackContext ? 'recommendation' : 'library',
  })
  const pace = behaviour?.medianSecondsPerChapter ?? null
  const catchUpMinutes = pace != null && chapters ? Math.max(1, Math.round((pace * chapters) / 60)) : null
  const paceMinutes = pace != null ? Math.max(1, Math.round(pace / 60)) : 0
  const catchUpHours = catchUpMinutes != null ? Math.round(catchUpMinutes / 60) : 0
  // Opened from the reader's own series: the rail it came from is "More like this", said of that series.
  const origin = trail?.stops[0]?.origin ? trail.stops[0].item.title : null
  const reason = stop?.lens
    ? hopReason(stop)
    : ((item ? engineReason(item) : null) ??
      (origin && trail?.at === 1 ? { Glyph: IconIntersect, text: t`More like ${origin}` } : null))
  // Why this pick, for the title the window was opened on: a hop has its own reason in the line above the title.
  const queryClient = useQueryClient()
  const openedId = openedItem?.providerId
  // Once per opening: a thumbs down fetches the week again without the pick, and the panel must not go with it.
  const weeklyReason = useMemo(
    () => weeklyReasonFor(queryClient, openedFrom, openedId),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [queryClient, openedId, openCount],
  )
  const why = item && onOpenedStop ? whyParts(item, weeklyReason) : null
  // One column, the width of `.detail-split`'s own: the panel follows the synopsis instead of the tags.
  const oneColumn = useMediaQuery('(max-width: 56.25em)', false, { getInitialValueInEffect: false })
  const glance = useGlanceColumn({
    detailId: detail?.providerId,
    reviewCount: reviews.data
      ? reviews.data.reviews.length + reviews.data.quickTakes.length
      : reviews.isLoading
        ? null
        : 0,
    oneColumn,
  })
  const glancePanel = detail && <DiscoverGlance ref={glance.glanceRef} detail={detail} onNavigate={onClose} />
  const whyPanel = why && (
    <WhyThisPick
      why={why}
      seriesIdFor={seriesIdFor}
      onLeave={onClose}
      onOpen={(next) => actions.hopTo({ item: next, lens: null, from: null })}
    />
  )
  // The wire value picks the label and an unknown one falls through as itself, which is what
  // `useLabel` does with a plain string.
  const genreLabel = (g: string) => renderLabel(GENRE_LABELS[g] ?? g)
  const glossary = useGlossaryOptions()
  // The series whose synopsis is open, so the next title starts collapsed again. Keyed by id, not
  // text: the text changes once the detail loads.
  const [openSynopsis, setOpenSynopsis] = useState<string | null>(null)
  const synopsisKey = item?.providerId ?? null
  const glossaryTags = detail?.tags.map((tag) => tag.name) ?? []
  const typeLabel = detail?.type ? renderLabel(TYPE_LABELS[detail.type] ?? detail.type) : null
  const titleLength = title.length > 70 ? 'long' : title.length > 36 ? 'medium' : undefined

  const links = detail?.links ?? []
  const sourceRatings = detail?.sourceRatings ?? []

  // Named locals for the tooltip sentence below: Lingui only names a placeholder after the
  // expression when it is a plain identifier, so a member access or a formatter call would
  // otherwise extract as an unlabelled {0}.
  const readerHint = detail?.readerHint ?? null
  const readerHintReaders = readerHint?.readers ?? 0
  // A gap, never two absolute scores: the baseline is the AniList sample's mean, not the MangaBaka
  // aggregate in the star, so printing it read as the card contradicting itself.
  const readerHintGap = readerHint ? formatFixedDecimal(Math.abs(readerHint.score - readerHint.baseline) / 10, 1) : null
  const readerHintHigher = readerHint ? readerHint.score > readerHint.baseline : false

  return (
    // Explicit zIndex: Discover's fullscreen "Show all" modal (FeedExpandModal) can open this
    // one from a card click inside it, and both default to the same Mantine modal z-index, so
    // whichever mounted first would otherwise win and this modal opened from behind it.
    //
    // No padding and no Mantine close button: the hero band bleeds to the modal's own edges, and a
    // header row above it would push the art down and put a hairline across the top of the card.
    <Modal
      phone="own"
      opened={isOpen}
      onClose={onClose}
      onExitTransitionEnd={() => {
        if (!isOpenRef.current) setKeptItem(null)
      }}
      // The preview reader portals out of the card, so while it is up the card must neither take
      // Escape for itself nor pull focus back from the reader's controls.
      // A deeper page of the add card takes Escape to step back a page.
      // So does an open trail panel, which closes on its own Escape.
      closeOnEscape={!previewing && !cardDeep && panel == null}
      trapFocus={!previewing}
      // A width, not a Mantine size step: the two-column body wants ~1180px, and the calc keeps it
      // off the edges of a laptop screen rather than relying on the modal's own max-width.
      size="min(1180px, calc(100vw - 3rem))"
      radius="lg"
      title={null}
      attributes={{ content: { 'aria-label': title || t`Series details` } }}
      padding={0}
      withCloseButton={false}
      zIndex={1000}
      // Mantine reserves 5vh above and below by default, and caps the card at what is left. Two
      // gives the modal most of the screen and still keeps it a card rather than a page.
      yOffset="2vh"
      // A flex column all the way down, so the body takes whatever height the band leaves instead
      // of a stylesheet guessing at the band's height. `max-height` rather than `height`: a series
      // with a short synopsis and no reviews still gets a card its own size.
      styles={{
        content: { maxHeight: 'min(94dvh, 1200px)' },
        body: { flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' },
      }}
    >
      {item === null ? null : (
        // The class carries the positioning the floating close button needs. Mantine's own content
        // element is not positioned, so without it the button anchors to the viewport and lands in
        // the top-right corner of the screen rather than of the card.
        <div
          className="discover-modal-root"
          data-bar={barShown || undefined}
          data-card-rest={cardRest != null || undefined}
          data-card-deep={cardDeep || undefined}
          style={
            {
              '--card-rest': cardRest != null ? `${cardRest}px` : undefined,
              '--card-overhang': `${cardOverhang}px`,
            } as CSSProperties
          }
        >
          <CloseButton
            className="discover-modal-close"
            size="lg"
            aria-label={t`Close`}
            onClick={onClose}
          />
          {onReroll && !hopped && (
            <Tooltip label={t`Roll again`}>
              <ActionIcon
                className="discover-modal-reroll"
                size="lg"
                variant="subtle"
                aria-label={t`Roll again`}
                onClick={reroll}
              >
                <DiceIcon spinRef={diceScope} />
              </ActionIcon>
            </Tooltip>
          )}

          <div className="discover-scroll" ref={setScroller}>
          {/* Sticky at zero height, so it costs the band no room and only shows once scrolled. */}
          <div className="discover-bar-anchor">
            <div className="discover-bar" data-shown={barShown || undefined} inert={!barShown}>
              {trail && trailing && <TrailBarBack trail={trail} onBack={back} />}
              {cover && (
                <img
                  ref={barPosterRef}
                  className="discover-bar-poster"
                  src={cover}
                  alt=""
                  style={thumbHashStyle(item?.thumbHash)}
                />
              )}
              <div className="discover-bar-identity">
                <div className="discover-bar-title">{title}</div>
                <Text component="div" size="xs" c="var(--ink-3)" className="discover-bar-meta">
                  <MetaList
                    inline
                    items={[
                      score != null ? (
                        <span key="score" className="discover-bar-score">
                          <IconStarFilled size={12} />
                          {formatFixedDecimal(score / 10, 1)}
                          {scoreWordShown && <span className="discover-bar-word">{scoreWordShown}</span>}
                        </span>
                      ) : null,
                      <span key="status" style={{ color: `var(--${statusToken(status.color)})` }}>
                        {renderLabel(status.label)}
                      </span>,
                      chapters != null ? plural(chapters, { one: '# chapter', other: '# chapters' }) : null,
                      year,
                    ]}
                  />
                </Text>
              </div>
              <div className="discover-bar-actions">
                {trail && trailing && (
                  <TrailBarStops
                    trail={trail}
                    actions={actions}
                    seriesIdFor={seriesIdFor}
                    open={panel === 'bar'}
                    setOpen={(opened) => setPanel(opened ? 'bar' : null)}
                  />
                )}
                {inLibrarySeriesId == null && (
                  <ShortlistButton compact providerId={item.providerId} title={title} cover={item.thumbUrl ?? cover} source={savedFrom} />
                )}
                {/* The add panel portals its own primary action in here, so the bar's button is the
                    same add with the same settings, not a second copy of the form's state. */}
                <div ref={setBarSlot} className="discover-bar-slot" />
              </div>
              <CloseButton className="discover-bar-close" size="lg" aria-label={t`Close`} onClick={onClose} />
            </div>
          </div>

          <Box className="series-hero" data-compact data-trail={trailing || undefined}>
            <div className="discover-hero-art-clip" aria-hidden>
              <HeroBackdrop coverUrl={cover} />
            </div>
            {trail && trailing && (
              <TrailBar
                trail={trail}
                actions={actions}
                onBack={back}
                panelOpen={panel === 'band'}
                onPanel={(opened) => setPanel(opened ? 'band' : null)}
                seriesIdFor={seriesIdFor}
              />
            )}

            <div className="series-hero-body">
              {/* Identity against the one thing there is to do with it, the way the series page
                  puts Progress beside its own title block. */}
              <div className="series-hero-content">
                <Group ref={heroRowRef} align="flex-start" gap={26} wrap="nowrap" className="series-hero-row">
                  {cover ? (
                    <span className="hero-poster-frame" style={thumbHashStyle(item?.thumbHash)}>
                      <img
                        {...posterReveal}
                        data-fade=""
                        className="series-hero-poster"
                        data-series-cover={inLibrarySeriesId ?? undefined}
                        src={cover}
                        alt=""
                      />
                    </span>
                  ) : (
                    // Sized here rather than through `.series-hero-poster`: Skeleton drives its own
                    // height from a CSS variable at the same specificity, so which one wins would
                    // come down to stylesheet order. The class only carries the phone rule that
                    // takes the poster slot out entirely.
                    <Skeleton
                      animate={!isError}
                      className="discover-poster-skeleton"
                      w={176}
                      h={264}
                      radius="var(--radius-hero)"
                      style={{ flexShrink: 0 }}
                    />
                  )}

                  <div className="hero-column hero-continue" style={{ flex: 1, minWidth: 0 }}>
                    {/* The same reason the card gave, so opening it carries on from what was said. */}
                    {reason && (
                      <div className="hero-kicker">
                        <reason.Glyph size={13} />
                        {reason.text}
                      </div>
                    )}
                    {/* Capped at three lines, set smaller as the title gets longer: a light-novel
                        title at display size filled half the card before the synopsis started. The
                        whole title is the tooltip. */}
                    <Title
                      order={1}
                      className="series-hero-title"
                      data-length={titleLength}
                      title={title || undefined}
                    >
                      {title || (isError ? t`Couldn't load this title` : '')}
                    </Title>

                    {/* Same chips as the series page's band, from the same maps: a result and the
                        series it becomes read as one object, not two vocabularies. */}
                    <HeroChips
                      status={detail?.status ?? item?.status ?? ''}
                      contentRating={detail?.contentRating}
                      typeLabel={typeLabel}
                      year={year}
                      hasAnime={detail?.hasAnime}
                    >
                      {/* Only ever rendered when the server decided there is something to say, which
                          is about one series in nine: the cohorts have to disagree with the wider
                          reader crowd by at least half a star. Deliberately a direction rather than a
                          second number - measured, a cohort score shown on every series renders the
                          same digits as the aggregate beside it nine times out of ten. */}
                      {readerHint && (
                        <Tooltip
                          maw={260}
                          label={
                            readerHintHigher
                              ? plural(readerHintReaders, {
                                  one: `# AniList reader with reading habits like yours scored this ${readerHintGap} higher than AniList readers overall.`,
                                  other: `# AniList readers with reading habits like yours scored this ${readerHintGap} higher than AniList readers overall.`,
                                })
                              : plural(readerHintReaders, {
                                  one: `# AniList reader with reading habits like yours scored this ${readerHintGap} lower than AniList readers overall.`,
                                  other: `# AniList readers with reading habits like yours scored this ${readerHintGap} lower than AniList readers overall.`,
                                })
                          }
                        >
                          <span
                            className="series-hero-status"
                            style={{
                              color: readerHintHigher ? 'var(--ok)' : 'var(--warn)',
                              background: readerHintHigher ? 'var(--ok-soft)' : 'var(--warn-soft)',
                            }}
                            tabIndex={0}
                          >
                            {readerHintHigher ? <IconTrendingUp size={13} /> : <IconTrendingDown size={13} />}
                            {readerHintHigher ? (
                              <Trans>Higher for readers like you</Trans>
                            ) : (
                              <Trans>Lower for readers like you</Trans>
                            )}
                          </span>
                        </Tooltip>
                      )}
                    </HeroChips>

                    <HeroLength
                      chapters={chapters}
                      volumes={volumes}
                      completed={(detail?.status ?? item?.status) === 'Completed'}
                      extra={
                        catchUpMinutes != null && (
                          <Tooltip
                            maw={260}
                            label={plural(chapters ?? 0, {
                              one: `# chapter at your usual ${paceMinutes} min a chapter.`,
                              other: `# chapters at your usual ${paceMinutes} min a chapter.`,
                            })}
                          >
                            <span className="hero-length-time" tabIndex={0}>
                              <IconClock size={16} />
                              {catchUpMinutes < 90 ? t`~${catchUpMinutes} min to read` : t`~${catchUpHours} h to read`}
                            </span>
                          </Tooltip>
                        )
                      }
                    />

                    {/* The score where it stands, and the sites with their own scores on them. */}
                    {(score != null || links.length > 0 || sourceRatings.length > 0) && (
                      <div className="hero-scoreline">
                        {score != null && <ScoreFigure score={score} standing={detail?.scoreStanding} />}
                        <ScoredSiteChips links={links} sourceRatings={sourceRatings} />
                      </div>
                    )}
                  </div>
                </Group>

                {/* One card for everything there is to do with the series: the add settings, the
                    add itself last, and the lighter actions as the card's footer. Top-aligned with
                    the poster, so the band has one top line. */}
                <div className="discover-action-col" ref={actionColRef}>
                  <div className="discover-action-slot">
                    <div className="discover-action-card" ref={setActionCard}>
                      {/* Keyed by provider id: a half-filled request belongs to the series it was
                          started for, and remounting is a cheaper reset than clearing six fields. */}
                      <DiscoverLibraryRail
                        key={item.providerId}
                        item={item}
                        detail={detail}
                        add={add}
                        onClose={onClose}
                        barSlot={barSlot}
                        onDeepChange={onCardDeep}
                        posterRef={posterRef}
                        barPosterRef={barPosterRef}
                      />
                      {/* Second only to the add: reading a chapter is how most people decide. Hidden
                          with CSS on a settings sub-page, since unmounting it drops the preview job. */}
                      {inLibrarySeriesId == null && (
                        <div className="discover-card-preview">
                          <PreviewChapterButton
                            key={`preview-${item.providerId}`}
                            providerId={item.providerId}
                            title={title}
                            onRead={() => setPreviewFor(item.providerId)}
                          />
                        </div>
                      )}
                      <div className="discover-card-footer">
                        {inLibrarySeriesId == null && (
                          <ShortlistButton
                            key={`shortlist-${item.providerId}`}
                            compact
                            providerId={item.providerId}
                            title={title}
                            cover={item.thumbUrl ?? cover}
                            source={savedFrom}
                          />
                        )}
                        <RecommendationFeedbackMenu
                          providerId={item.providerId}
                          title={title}
                          cover={item.thumbUrl ?? cover}
                          compact
                        />
                        {!whereNextEmpty && (
                          <Button
                            className="where-next-jump"
                            size="compact-sm"
                            variant="subtle"
                            leftSection={<IconArrowDown size={16} />}
                            onClick={jumpToWhereNext}
                          >
                            <Trans>Where next</Trans>
                          </Button>
                        )}
                      </div>
                    </div>
                  </div>
                  {inLibrarySeriesId == null && (
                    <ShortlistNote key={`note-${item.providerId}`} providerId={item.providerId} visible={shortlisted} />
                  )}
                </div>
              </div>

            </div>
          </Box>

          <div className="discover-body" ref={bodyRef}>
          <div className="detail-split" ref={glance.splitRef}>
              <div className="detail-main" ref={glance.mainRef}>
                <Panel>
                  <Stack gap="md">
                    <PanelTitle order={2} icon={IconFileText}>
                      <Trans>Synopsis</Trans>
                    </PanelTitle>

                    {/* Only when the card brought no synopsis of its own: above one, it pushes the text down and then away. */}
                    {isLoading && !detail && !item.description && (
                      <Stack gap="xs">
                        <Skeleton h={12} />
                        <Skeleton h={12} />
                        <Skeleton h={12} w="70%" />
                      </Stack>
                    )}
                    {isError && !detail && (
                      <Group gap="sm">
                        <Text size="sm" c="var(--ink-3)">
                          <Trans>Couldn't load the details for this title.</Trans>
                        </Text>
                        <Button size="xs" variant="default" onClick={() => void refetch()}>
                          <Trans>Retry</Trans>
                        </Button>
                      </Group>
                    )}

                    {(detail?.description || item.description) && (
                      <Spoiler
                        maxHeight={120}
                        showLabel={t`Show more`}
                        hideLabel={t`Show less`}
                        attributes={{ content: { 'aria-label': t`Synopsis` } }}
                        expanded={openSynopsis !== null && openSynopsis === synopsisKey}
                        onExpandedChange={(open) => setOpenSynopsis(open ? synopsisKey : null)}
                      >
                        {/* A glossary word below the fold takes keyboard focus, so that opens the whole
                            text rather than scrolling the clipped box out from under the reader. A
                            tap focuses the word too, and must only open its card. */}
                        <Text
                          size="sm"
                          c="var(--ink-3)"
                          style={{ whiteSpace: 'pre-line', lineHeight: 1.66 }}
                          onFocusCapture={(e) => {
                            if (keyboardFocus(e)) setOpenSynopsis(synopsisKey)
                          }}
                        >
                          <GlossaryText
                            text={cleanSynopsis(detail?.description ?? item.description) ?? ''}
                            tags={glossaryTags}
                            raw={detail?.description ?? item.description}
                          />
                        </Text>
                      </Spoiler>
                    )}
                    {/* Said out loud rather than left as a titled panel with nothing under it. */}
                    {detail && !detail.description && !item.description && (
                      <Text size="sm" c="var(--ink-4)">
                        <Trans>The catalogue has no synopsis for this one.</Trans>
                      </Text>
                    )}

                    {detail?.animeResume && (
                        <AnimeResumeCallout
                            resume={detail.animeResume}
                            variant="catalogue"
                            inLibrarySeriesId={inLibrarySeriesId ?? detail.animeResume?.inLibrarySeriesId ?? null}
                        />
                    )}

                    {(detail?.animeStart || detail?.animeEnd) && (
                        <>
                          <Divider color="var(--hairline)"/>
                          <PanelTitle>
                            <Trans>Anime coverage</Trans>
                          </PanelTitle>
                          <AnimeCoverageBar
                              start={detail.animeStart}
                              end={detail.animeEnd}
                              totalChapters={detail.totalChapters}
                              hideResumeHint={Boolean(detail?.animeResume)}
                          />
                        </>
                    )}

                    {/* The genre row's place while the details load under a synopsis the card already had. */}
                    {isLoading && !detail && item.description && (
                      <>
                        <Divider color="var(--hairline)" />
                        <Group gap={6} aria-hidden>
                          {[64, 76, 58, 70].map((w) => (
                            <Skeleton key={w} h={28} w={w} radius="sm" />
                          ))}
                        </Group>
                      </>
                    )}
                    {/* The genres close the synopsis they summarise. The band only carries what a
                        glance needs, and the tags have a panel of their own below. */}
                    {detail && detail.genres.length > 0 && (
                      <>
                        <Divider color="var(--hairline)" />
                        <TagChips>
                          {detail.genres.map((g) => (
                            <GlossedChip key={g} name={g} label={genreLabel(g)} options={glossary} />
                          ))}
                        </TagChips>
                      </>
                    )}
                  </Stack>
                </Panel>

                {oneColumn && whyPanel}

                {detail && detail.tags.length > 0 && <DiscoverTags tags={detail.tags} />}

                {glance.column === 'main' && glancePanel}
              </div>

              {/* The column beside the reading one: what other readers made of it, then the facts
                  about it when they fit better here than under the tags. Mounted only once there is
                  something to put in it, which is what lets `.detail-split` drop the track and give
                  the synopsis the whole width. */}
              {(detail || (whyPanel && !oneColumn)) && (
                <div className="detail-aside" ref={glance.asideRef}>
                  {!oneColumn && whyPanel}
                  {detail && <DiscoverReviews providerId={item?.providerId ?? detail.providerId} ids={detail} />}
                  {glance.column === 'aside' && glancePanel}
                </div>
              )}
            </div>
            <WhereNext
              ref={whereNextRef}
              data={rabbit.data}
              loading={rabbit.isFetching}
              stale={rabbit.isPlaceholderData}
              pending={!whereNextWanted}
              stopId={item.providerId}
              lens={lens}
              onLens={setLens}
              onHop={onHop}
              seriesIdFor={seriesIdFor}
            />
          </div>
          </div>
          {previewing && (
            <SeriesPreviewReader
              providerId={item.providerId}
              title={title}
              coverUrl={cover}
              seriesType={detail?.type ?? null}
              onClose={() => setPreviewFor(null)}
              add={add}
              shortlistSource={savedFrom ?? OTHER_SOURCE}
              onLeave={() => {
                setPreviewFor(null)
                onClose()
              }}
            />
          )}
        </div>
      )}
    </Modal>
  )
}
