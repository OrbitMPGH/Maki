import { memo, useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { Button, Group, Skeleton } from '@mantine/core'
import { IconBook, IconPlayerTrackNext } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import type { HomeReadingItem } from '../../api/hooks'
import { warmReaderCredits } from '../../api/reader'
import { reduceMotion } from '../../lib/a11yPrefs'
import { fadeInImage } from '../../lib/useImageReveal'
import { useCoverTint } from '../../lib/coverTint'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'
import { HeroBackdrop } from '../series/HeroBackdrop'
import { RailSkeleton } from '../ui/RailSkeleton'
import { SectionHeader } from '../ui/SectionHeader'
import { relativeTime } from '../ui/time'
import { NextUpList, NextUpListSkeleton } from './NextUpList'
import { ReadingCardMenu } from './ReadingCardMenu'
import { ReadingRail } from './ReadingRail'
import { serverChapterLabel } from '../../format'
import { HomeHeroPills, HomeHeroStage, useHomeHeroViews } from './ContinueHeroViews'

export type HeroQueue = 'tray' | 'beside'

function accentStyle(item: HomeReadingItem): CSSProperties | undefined { return item.coverAccent ? ({ '--series-accent': item.coverAccent } as CSSProperties) : undefined }
export const ContinueHero = memo(function ContinueHero({ items, glance, queue = 'tray' }:  { items: HomeReadingItem[]; glance?: ReactNode; queue?: HeroQueue }) {
  const [lead, ...rest] = items
  const { t } = useLingui()
  useCoverTint(lead?.coverUrl)
  if (!lead) return null
  const lane =
    queue === 'beside' ? (
      <div className="continue-lead" data-queue="beside" data-solo={rest.length === 0 || undefined}>
        <ContinueHeroCard item={lead} glance={glance} />
        {rest.length > 0 && <NextUpList items={rest} />}
      </div>
    ) : (
      <div className="continue-lead">
        <ContinueHeroCard item={lead} glance={glance} />
        {rest.length > 0 && (<div className="continue-tray"><SectionHeader icon={IconPlayerTrackNext} title={t`Next up`} count={rest.length} /><ReadingRail items={rest} /></div>)}
      </div>
    )
  return <div className="continue-section" data-queue={queue}> {lane} {glance && <div className="continue-glance-below">{glance}</div>} </div>
})

export function ContinueHeroSkeleton({ queue = 'tray' }: { queue?: HeroQueue }) {
  return (
    <div className="continue-section" data-queue={queue} aria-hidden>
      <div className="continue-lead" data-queue={queue === 'beside' ? 'beside' : undefined}>
        <div className="continue-hero">
          <div className="continue-hero-body">
            <div className="continue-hero-poster"> <Skeleton w="100%" h="100%" radius={0} /> </div>
            <div className="continue-hero-copy">
              <Skeleton h={14} w={118} mb={8} />
              <Skeleton h={44} w="64%" radius="sm" />
              <div className="continue-hero-when"> <Skeleton h={14} w={132} /> </div>
              <Group gap="xs" mt={14}> <Skeleton h={18} w={96} /> <Skeleton h={14} w={76} /> </Group>
              <Skeleton h={6} w="min(440px, 100%)" mt={10} radius="xl" />
              <div className="continue-hero-unread continue-hero-skeleton-slot"> <Skeleton h={26} w={84} radius="md" /> </div>
              <div className="continue-hero-actions"><Skeleton h={36} w={116} radius="md" /><Skeleton h={36} w={116} radius="md" /><Skeleton h={36} w={36} radius="md" /></div>
            </div>
          </div>
        </div>
        {queue === 'beside' ? (<NextUpListSkeleton />) : (<div className="continue-tray"> <div className="section-header"> <Skeleton h={14} w={92} /> </div> <RailSkeleton flush /> </div>)}
      </div>
    </div>
  )
}
interface PosterLayerState { shown: string | null; prev: string | null; entering: boolean }
const ContinueHeroCard = memo(function ContinueHeroCard({ item, glance }:  { item: HomeReadingItem; glance?: ReactNode }) {
  const { t } = useLingui()
  useEffect(() => warmReaderCredits(item.chapterId), [item.chapterId])
  const [posterLayer, setPosterLayer] = useState<PosterLayerState>(() => ({ shown: item.coverUrl, prev: null, entering: false }))
  const posterFadeMs = pacedMs(DUR.slow)
  useEffect(() => {
    if (item.coverUrl === posterLayer.shown) return
    if (!item.coverUrl || reduceMotion()) { setPosterLayer({ shown: item.coverUrl, prev: null, entering: false }); return }
    let cancelled = false
    const commit = () => {
      if (cancelled) return
      setPosterLayer((cur) => cur.shown === item.coverUrl ? cur : { shown: item.coverUrl, prev: cur.shown, entering: cur.shown !== null })
    }
    const img = new Image()
    img.src = item.coverUrl
    if (img.complete) { commit() } else { img.onload = commit; img.onerror = commit }
    return () => { cancelled = true; img.onload = null; img.onerror = null }
  }, [item.coverUrl, posterLayer.shown])
  useEffect(() => {
    if (!posterLayer.entering || !posterLayer.prev) return
    const timer = window.setTimeout(() => { setPosterLayer((cur) => (cur.entering ? { shown: cur.shown, prev: null, entering: false } : cur)) }, posterFadeMs + 60)
    return () => window.clearTimeout(timer)
  }, [posterLayer.entering, posterLayer.prev, posterLayer.shown, posterFadeMs])
  const copyRef = useRef<HTMLDivElement>(null)
  const prevLeadKeyRef = useRef<string | null>(null)
  const leadKey = `${item.seriesId}:${item.chapterId}`
  useLayoutEffect(() => {
    const prev = prevLeadKeyRef.current
    prevLeadKeyRef.current = leadKey
    if (prev === null || prev === leadKey || reduceMotion()) return
    const copy = copyRef.current
    if (!copy) return
    const targets: HTMLElement[] = getComputedStyle(copy).display === 'contents' ? Array.from(copy.children).filter((el): el is HTMLElement => el instanceof HTMLElement) : [copy]
    const anims: Animation[] = []
    for (const el of targets) {
      if (!el.animate) continue
      for (const running of el.getAnimations()) running.cancel()
      anims.push(el.animate([{ opacity: 0, transform: 'translateY(6px)' }, { opacity: 1, transform: 'none' }], { duration: pacedMs(DUR.slide), easing: EASE_CSS, fill: 'backwards' }))
    }
    return () => { for (const a of anims) a.cancel() }
  }, [leadKey])
  const hasProgress = item.pageCount > 0
  const resumePct = hasProgress ? Math.min(100, (item.page / item.pageCount) * 100) : 0
  const started = item.page > 0
  const lastRead = relativeTime(item.lastReadAt, 'narrow')
  const { seriesTitle, pageCount } = item
  const chapterLabel = serverChapterLabel(item.chapterLabel)
  const pageNumber = item.page + 1
  const views = useHomeHeroViews(item)
  return (
    <div
      className={item.coverAccent ? 'continue-hero has-accent' : 'continue-hero'} style={accentStyle(item)}
      data-glance={glance ? '' : undefined} data-home-panel={views.panel !== 'none' ? views.panel : undefined}
    >
      <HeroBackdrop coverUrl={item.coverUrl} fullCover />
      <div className="continue-hero-body">
        <Link
          to={`/read/${item.chapterId}`} className="continue-hero-poster" data-series-cover={item.seriesId}
          aria-label={ started ? t`Resume ${seriesTitle}, ${chapterLabel}` : t`Start ${seriesTitle}, ${chapterLabel}` }
        >
          {posterLayer.prev && (<img src={posterLayer.prev} alt="" decoding="async" aria-hidden className="continue-hero-poster-prev" />)}
          {posterLayer.shown ? (
            <img
              {...fadeInImage} key={posterLayer.shown} src={posterLayer.shown} alt="" decoding="async" fetchPriority="high"
              className={posterLayer.entering ? 'continue-hero-poster-entering' : undefined} style={posterLayer.entering ? { animationDuration: `${posterFadeMs}ms` } : undefined}
            />
          ) : (<span className="continue-hero-placeholder">{seriesTitle}</span>)}
        </Link>
        <div ref={copyRef} className="continue-hero-copy">
          <div className="continue-hero-label">{started ? <Trans>Continue reading</Trans> : <Trans>New chapter</Trans>}</div>
          <h2 className="continue-hero-title"> <Link to={`/series/${item.seriesId}`}>{seriesTitle}</Link> </h2>
          {lastRead && (<div className="continue-hero-when"><Trans>Last read {lastRead}</Trans></div>)}
          <div className="continue-hero-chapter">
            <span>{chapterLabel}</span>
            {hasProgress && (
              <span className="continue-hero-pages">
                <Trans>
                  Page {pageNumber} of {pageCount}
                </Trans>
              </span>
            )}
          </div>
          {hasProgress && (
            <div className="continue-hero-bar" role="progressbar" aria-valuemin={0} aria-valuemax={pageCount} aria-valuenow={pageNumber} aria-label={t`Reading progress`}>
              <div className="continue-hero-fill" style={{ width: `${resumePct}%` }} />
            </div>
          )}
          <HomeHeroPills views={views} />
          <div className="continue-hero-actions">
            <Button component={Link} to={`/read/${item.chapterId}`} leftSection={<IconBook size={16} />}>{started ? <Trans>Resume</Trans> : <Trans>Start chapter</Trans>}</Button>
            <Button component={Link} to={`/series/${item.seriesId}`} variant="default"><Trans>Open series</Trans></Button>
            <ReadingCardMenu key={item.seriesId} item={item} className="continue-hero-menu" variant="default" size={36} />
          </div>
        </div>
        <HomeHeroStage views={views} />
        {glance}
      </div>
    </div>
  )
})
