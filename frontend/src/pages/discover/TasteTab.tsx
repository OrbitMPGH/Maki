import '../../styles/taste.css'
import { useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { Group, Skeleton, Stack, Text } from '@mantine/core'
import { IconAlertCircle, IconBooks, IconClock, IconCompass, IconRoute, IconTarget } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import type { RecommendationFilters, RecommendationItem, TasteGroup, TasteView } from '../../api/hooks'
import { useReadingBehaviour, useRootFolders, useSeriesIdLookup, useTasteInsights, useTasteProfile } from '../../api/hooks'
import { LazyDiscoverDetailModal as DiscoverDetailModal } from '../../components/discover/LazyDiscoverDetailModal'
import { sectionSource } from '../../api/shortlist'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { Panel } from '../../components/ui/Panel'
import { buildFiltersFromProfile, hasAnyFilter } from './tasteFilters'
import { SignalsCard } from './FeedbackLab'
import { Callout } from '../../components/ui/Callout'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, listState } from '../../components/ui/ListState'
import { isOfflineUnavailable } from '../../api/client'
import { TastePortrait } from './taste/TastePortrait'
import { SideLanes, TasteThemes } from './taste/TasteThemes'
import { StatsLink, TasteHabits } from './taste/TasteHabits'
import { TasteDrift } from './taste/TasteDrift'
import { TasteReach } from './taste/TasteReach'
import { TasteShelf } from './taste/TasteShelf'

function TasteSkeleton() {
  return (
    <Stack gap="md" className="discover-tab-body taste-tab" aria-hidden inert>
      <Panel p={{ base: 'md', sm: 'xl' }} className="taste-portrait">
        <div className="taste-portrait-main">
          <Group justify="space-between" gap="sm" wrap="wrap"><Skeleton h={26} w={170} radius="md" /><Skeleton h={30} w={270} radius="md" /></Group>
          <div className="taste-headline" style={{ gap: '0.24em' }}>{['58%', '54%', '52%'].map((w) => (<Skeleton key={w} h="0.8em" w={w} />))}</div>
          <Skeleton h={14} w={320} />
          <div className="taste-portrait-facts">
            <div><Skeleton h={14} w={150} mb="sm" /><Group gap={10}> {[132, 120, 128, 140, 124].map((w) => (<Skeleton key={w} h={30} w={w} radius="md" />))} </Group></div>
          </div>
          <div className="taste-portrait-figures"> {[60, 64, 110, 150].map((w) => (<Skeleton key={w} h={18} w={w} />))} </div>
          <Group gap="sm"> <Skeleton h={36} w={210} /> <Skeleton h={36} w={170} /> </Group>
        </div>
        <div className="taste-portrait-collage">{Array.from({ length: 8 }, (_, i) => (<Skeleton key={i} radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />))}</div>
      </Panel>
      <section className="taste-section">
        <div className="section-header"> <Skeleton h={18} w={190} /> </div>
        <div className="taste-themes">
          <Panel p={0} className="taste-theme-list">
            {[0, 1, 2].map((i) => (
              <div key={i} className="taste-theme-row"><Stack gap={8}> <Skeleton h={16} w="70%" /> <Skeleton h={12} w="50%" /> </Stack><Skeleton h={4} /><Skeleton h={12} /></div>
            ))}
          </Panel>
          <div className="taste-stage-col">
            <Panel className="taste-stage">
              <Skeleton h={26} w={260} mb="md" />
              <Group gap="sm" wrap="nowrap">{[0, 1, 2].map((i) => (<Skeleton key={i} w={148} radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />))}</Group>
            </Panel>
          </div>
        </div>
      </section>
    </Stack>
  )
}

export function TasteTab() {
  const { t } = useLingui()
  const [view, setView] = useState<TasteView>('read')
  const navigate = useNavigate()
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const insightsQuery = useTasteInsights(view)
  const behaviourQuery = useReadingBehaviour()
  const profileQuery = useTasteProfile(view)
  const { data: insights } = insightsQuery
  const { data: behaviour } = behaviourQuery
  const { data: profile } = profileQuery
  const insightsLoading = listState(insightsQuery) === 'pending'
  const behaviourLoading = listState(behaviourQuery) === 'pending'
  const profileLoading = listState(profileQuery) === 'pending'
  const filters = useMemo(() => (profile ? buildFiltersFromProfile(profile) : {}), [profile])
  const apply = (payload: RecommendationFilters = filters, seeds?: { id: number; title: string | null }[]) =>
    navigate('/discover/recommended', { state: { recommendationFilters: payload, seeds, source: 'taste-profile' } })
  const recommendGroup = (group: TasteGroup) => apply({}, group.seedIds.map((id) => ({ id, title: group.examples.find((m) => m.mangaBakaId === id)?.title ?? null })))
  if (insightsLoading || profileLoading) { return <TasteSkeleton /> }
  const switching = insightsQuery.isPlaceholderData || profileQuery.isPlaceholderData
  if (profileQuery.isError && !profile) {
    if (isOfflineUnavailable(profileQuery.error)) return <EmptyState compact framed title={t`Not available offline`} />
    return <ListError title={t`Couldn't read your profile`} error={profileQuery.error} onRetry={profileQuery.refetch} />
  }
  const nothingAtAll = (!behaviour || behaviour.chaptersRead === 0) && (!profile || profile.seriesCount === 0) && (!insights || insights.groups.length === 0)
  const settled = !insightsLoading && !behaviourLoading && !profileLoading
  if (nothingAtAll && !settled) { return <TasteSkeleton /> }
  const failed = [insightsQuery, behaviourQuery].find((q) => q.isError && !q.data)
  if (nothingAtAll && failed) {
    if (isOfflineUnavailable(failed.error)) return <EmptyState compact framed title={t`Not available offline`} />
    return <ListError title={t`Couldn't read your profile`} error={failed.error} onRetry={() => Promise.all([insightsQuery.refetch(), behaviourQuery.refetch()])} />
  }
  if (nothingAtAll) {
    const shelfToShow = view === 'read' && (profile?.libraryCount ?? 0) > 0
    return (
      <Stack gap="md" className="discover-tab-body">
        <EmptyState
          compact framed mood="asleep" title={t`Nothing to profile yet`} description={t`Read a few chapters and this fills in.`}
          actionLabel={shelfToShow ? t`Show everything you own` : undefined} onAction={() => setView('shelf')}
        />
        <SignalsCard />
      </Stack>
    )
  }
  const groupsNote = insights?.unavailable ?? insights?.groupsUnavailable
  return (
    <Stack gap="md" className="discover-tab-body taste-tab filter-results" data-stale={switching || undefined} aria-busy={switching || undefined}>
      <TastePortrait view={view} onView={setView} insights={insights} profile={profile} canRecommend={hasAnyFilter(filters)} onRecommend={() => apply()} />
      <section className="taste-section">
        <SectionHeader icon={IconCompass} title={t`Recurring themes`} count={insights?.groups.length ? insights.groups.length : undefined} />
        {groupsNote ? (<Callout tone="neutral" icon={IconAlertCircle}> {groupsNote} </Callout>) : (
          insights && insights.groups.length > 0 && (
            <TasteThemes
              groups={insights.groups} covered={insights.covered} oddOneOut={insights.oddOneOut} sideLanes={insights.sideLanes ?? []}
              onOpen={setDetailItem} seriesIdFor={seriesIdFor} onRecommend={recommendGroup} onRecommendSeeds={(seeds) => apply({}, seeds)}
            />
          )
        )}
        {(groupsNote || !insights?.groups.length) && insights?.sideLanes && insights.sideLanes.length > 0 && (
          <SideLanes lanes={insights.sideLanes} onRecommendSeeds={(seeds) => apply({}, seeds)} />
        )}
      </section>
      {insights?.shelfPicks && insights.shelfPicks.length > 0 && (
        <section className="taste-section"><SectionHeader icon={IconBooks} title={t`From your own shelf`} /><TasteShelf picks={insights.shelfPicks} /></section>
      )}
      {behaviour && behaviour.chaptersRead > 0 && (
        <section className="taste-section">
          <SectionHeader icon={IconClock} title={t`How you read`} chevron action={ <StatsLink section="habits"><Trans>Habits in Stats</Trans></StatsLink>} />
          <TasteHabits behaviour={behaviour} onFilters={(payload) => apply(payload)} />
        </section>
      )}
      {insights && !insights.unavailable && (
        <section className="taste-section">
          <SectionHeader icon={IconRoute} title={t`Where your taste has moved`} />
          {insights.driftUnavailable ? (<EmptyState compact framed mood="asleep" title={insights.driftUnavailable} />) : (<TasteDrift drift={insights.drift} />)}
        </section>
      )}
      {profile && profile.seriesCount > 0 && (
        <section className="taste-section">
          <SectionHeader icon={IconTarget} title={t`What you reach for`} chevron action={ <StatsLink section="taste"><Trans>Genre and tag counts in Stats</Trans></StatsLink>} />
          <TasteReach profile={profile} onFind={(payload) => apply(payload)} />
        </section>
      )}
      <section className="taste-section"> <SignalsCard layout="feed" /> </section>
      <Text c="var(--ink-3)" size="xs" mt="xs"><Trans>Reading history stays visible when a source is excluded from recommendations.</Trans></Text>
      <DiscoverDetailModal
        item={detailItem} feedbackContext={{ surface: 'taste' }} inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders} onClose={() => setDetailItem(null)} savedFrom={sectionSource('taste')}
      />
    </Stack>
  )
}
