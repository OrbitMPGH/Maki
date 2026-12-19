import '../styles/stats.css'
import { Suspense, useEffect, useMemo, useRef, useState, type ComponentType, type ReactNode } from 'react'
import { Button, Select, Skeleton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconPlayerPlay, IconUser } from '../lib/icons'
import { useActivityStats, useActivityYears } from '../api/hooks'
import { errorText } from '../api/errorText'
import { notifications } from '../lib/toast'
import { useStatsInsights } from '../api/stats'
import { useUsers } from '../api/auth'
import { useAuth } from '../auth/AuthProvider'
import { PageHeader } from '../components/ui/PageHeader'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { useLabel } from '../i18n-context'
import { LazyOverlay } from '../components/LazyOverlay'
import { retryableLazy } from '../lib/retryableLazy'
import { RangeControl } from './stats/RangeControl'
import { StatsRail } from './stats/StatsRail'
import { StatsSection } from './stats/StatsSection'
import { calendarRange, previousRange, rangeLabel, resolveRange, type RangePreset } from './stats/StatsRange'
import { STATS_SECTIONS, type StatsSectionKey } from './stats/sectionList'
import ReadingSection from './stats/sections/ReadingSection'
import type { StatsSectionProps } from './stats/sections/types'

const RhythmSection = retryableLazy(() => import('./stats/sections/RhythmSection'))
const TasteSection = retryableLazy(() => import('./stats/sections/TasteSection'))
const HabitsSection = retryableLazy(() => import('./stats/sections/HabitsSection'))
const LibrarySection = retryableLazy(() => import('./stats/sections/LibrarySection'))
const ProgressSection = retryableLazy(() => import('./stats/sections/ProgressSection'))
const LazyRewindIntro = retryableLazy(() => import('./rewind/RewindIntro').then((m) => ({ default: m.RewindIntro })))

const SECTION_COMPONENTS: Record<StatsSectionKey, ComponentType<StatsSectionProps>> = {
  reading: ReadingSection,
  rhythm: RhythmSection,
  taste: TasteSection,
  habits: HabitsSection,
  library: LibrarySection,
  progress: ProgressSection,
}
const WINDOWED_SECTIONS = new Set<StatsSectionKey>(['reading', 'rhythm', 'taste'])
const PICKER_SHOWN_KEY = 'maki.stats.reader-picker'

function DeferredStatsSection({ index, children }: { index: number; children: ReactNode }) {
  const [ready, setReady] = useState(index === 0)
  const hostRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (ready) return
    const el = hostRef.current
    const observer =
      el && typeof IntersectionObserver !== 'undefined'
        ? new IntersectionObserver(
            (entries) => {
              if (entries.some((e) => e.isIntersecting)) {
                setReady(true)
                observer?.disconnect()
              }
            },
            { rootMargin: '300px 0px' },
          )
        : null
    if (el) observer?.observe(el)
    const timer = window.setTimeout(() => setReady(true), 1200 + index * 250)
    return () => {
      observer?.disconnect()
      window.clearTimeout(timer)
    }
  }, [index, ready])

  if (!ready) {
    return (
      <div ref={hostRef} style={{ minHeight: 280 }}>
        <Skeleton h={260} radius="md" />
      </div>
    )
  }
  return <Suspense fallback={<Skeleton h={260} radius="md" />}>{children}</Suspense>
}

export default function StatsPage() {
  const { t, i18n } = useLingui()
  const renderLabel = useLabel()
  const currentYear = new Date().getFullYear()
  const { me } = useAuth()
  const isAdmin = me?.isAdmin ?? false
  const usersQuery = useUsers(isAdmin)
  const users = usersQuery.data
  const showPicker = isAdmin && !!users && users.length > 1
  const [pickerLastTime] = useState(() => {
    try { return localStorage.getItem(PICKER_SHOWN_KEY) === '1' } catch { return false }
  })
  useEffect(() => {
    if (!users) return
    try {
      if (showPicker) localStorage.setItem(PICKER_SHOWN_KEY, '1')
      else localStorage.removeItem(PICKER_SHOWN_KEY)
    } catch { /* storage unavailable */ }
  }, [users, showPicker])
  const [viewUserId, setViewUserId] = useState<number | undefined>(undefined)

  const { data: years } = useActivityYears(viewUserId)
  const yearOptions = (years?.length ? years : [currentYear]).map(String)
  const earliestYear = years?.length ? Math.min(...years) : currentYear

  const [preset, setPreset] = useState<RangePreset>('30d')
  const [year, setYear] = useState(currentYear)
  const [month, setMonth] = useState<number | null>(null)
  const range = useMemo(() => resolveRange(preset, year, month, earliestYear), [preset, year, month, earliestYear])
  const previous = useMemo(() => previousRange(preset, range), [preset, range])
  // rangeLabel reads the catalogue when it runs, so the locale has to be a dependency.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const windowLabel = useMemo(() => rangeLabel(preset, year, month), [preset, year, month, i18n.locale])

  const [introOpen, setIntroOpen] = useState(false)
  const rewindYear = preset === 'year' ? year : currentYear
  const rewindRange = useMemo(() => calendarRange(rewindYear, null), [rewindYear])
  const {
    data: rewindData,
    isPlaceholderData: rewindPlaceholder,
    isFetching: rewindLoading,
    isError: rewindError,
    refetch: refetchRewind,
  } = useActivityStats(rewindRange.from, rewindRange.to, viewUserId, introOpen || (preset === 'year' && month === null))
  // Placeholder belongs to the previous year or reader, never this Rewind.
  const rewindStats = rewindPlaceholder ? undefined : rewindData
  const rewindVisible = introOpen && !rewindError && Boolean(rewindStats)
  const totals = rewindStats?.totals
  const canPlayRewind =
    years !== undefined
      ? years.includes(rewindYear)
      : totals !== undefined &&
        [totals.chaptersRead, totals.volumesRead, totals.readingSeconds, totals.chaptersDownloaded, totals.seriesAdded, totals.seriesRemoved].some(
          (n) => n > 0,
        )

  // Mirror section queries so switching ranges dims stale panels smoothly until fresh data arrives.
  const activityQuery = useActivityStats(range.from, range.to, viewUserId)
  const insightsQuery = useStatsInsights(range.from, range.to, viewUserId, !!activityQuery.data?.readTrackingAvailable)
  const rangeStale = activityQuery.isPlaceholderData || insightsQuery.isPlaceholderData

  const sectionProps: StatsSectionProps = { userId: viewUserId, range, previous, preset, windowLabel }
  const scopes: Partial<Record<StatsSectionKey, string>> = { habits: t`All time`, library: t`Whole library` }

  async function openRewind() {
    setIntroOpen(true)
    if (rewindStats && !rewindError) return
    const result = await refetchRewind()
    if (!result.isError) return
    setIntroOpen(false)
    // Without real data of its own, the global query toast already reports the failure.
    if (result.data !== undefined && !result.isPlaceholderData) {
      notifications.show({ color: 'var(--danger)', message: errorText(result.error) })
    }
  }

  return (
    <SurfaceFrame width="full" pageStyle="editorial">
      <LazyOverlay
        open={Boolean(rewindVisible && rewindStats)}
        onFailed={() => {
          LazyRewindIntro.reset()
          setIntroOpen(false)
        }}
      >
        {() =>
          rewindVisible && rewindStats ? (
            <LazyRewindIntro stats={rewindStats} label={String(rewindYear)} onClose={() => setIntroOpen(false)} />
          ) : null
        }
      </LazyOverlay>

      <PageHeader
        title={<Trans>Stats</Trans>}
        className="stats-page-header"
        actions={
          <>
            {isAdmin && pickerLastTime && usersQuery.isLoading && (
              <Skeleton h={36} w={{ base: 120, xs: 180 }} radius="sm" aria-hidden />
            )}
            {showPicker && (
              <Select
                data={users
                  .filter((u) => !u.pendingSetup)
                  .map((u) => ({ value: String(u.id), label: u.displayName || u.userName }))}
                value={viewUserId === undefined ? String(me?.id ?? '') : String(viewUserId)}
                onChange={(v) => setViewUserId(v && Number(v) !== me?.id ? Number(v) : undefined)}
                w={{ base: 'auto', xs: 180 }}
                size="sm"
                leftSection={<IconUser size={16} />}
                aria-label={t`Reader`}
              />
            )}
            {viewUserId === undefined && (
              <Button
                leftSection={<IconPlayerPlay size={16} />}
                onClick={openRewind}
                disabled={!canPlayRewind}
                loading={introOpen && rewindLoading && !rewindStats}
                title={t`Play the ${rewindYear} retrospective`}
              >
                <Trans>Play Rewind</Trans>
              </Button>
            )}
          </>
        }
      />

      <StatsRail
        end={
          <RangeControl
            preset={preset}
            onPresetChange={setPreset}
            year={year}
            onYearChange={setYear}
            month={month}
            onMonthChange={setMonth}
            yearOptions={yearOptions}
            size="xs"
            pending={rangeStale}
          />
        }
      />

      <div className="stats-layout">
        {STATS_SECTIONS.map((s, idx) => {
          const Section = SECTION_COMPONENTS[s.key]
          return (
            <StatsSection
              key={s.key}
              sectionKey={s.key}
              icon={s.icon}
              title={renderLabel(s.label)}
              scope={scopes[s.key]}
              stale={rangeStale && WINDOWED_SECTIONS.has(s.key)}
            >
              {s.key === 'reading' ? (
                <Section {...sectionProps} />
              ) : (
                <DeferredStatsSection index={idx}>
                  <Section {...sectionProps} />
                </DeferredStatsSection>
              )}
            </StatsSection>
          )
        })}
      </div>
    </SurfaceFrame>
  )
}
