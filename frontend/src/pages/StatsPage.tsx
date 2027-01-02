import '../styles/stats'
import { Suspense, useEffect, useLayoutEffect, useMemo, useRef, useState, type ComponentType, type ReactNode } from 'react'
import { Select, Skeleton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconPlayerPlay, IconUser } from '../lib/icons'
import { useActivityStats, useActivityYears } from '../api/hooks'
import { notifications } from '../lib/toast'
import { useRewind, useSaveRewindCard, yearToPlay } from '../api/rewind'
import { useStatsInsights } from '../api/stats'
import { useUsers } from '../api/auth'
import { useAuth } from '../auth/AuthProvider'
import { PageHeader } from '../components/ui/PageHeader'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { useLabel } from '../i18n-context'
import { LazyOverlay } from '../components/LazyOverlay'
import { retryableLazy } from '../lib/retryableLazy'
import { onScrollRestored, pendingScrollRestore } from '../lib/navHistory'
import { usePhoneWidth } from '../lib/phoneWidth'
import { STATS_READER, usePageState } from '../lib/pageState'
import { RangeControl } from './stats/RangeControl'
import { RangeMenu } from './stats/RangeMenu'
import { StatsRail } from './stats/StatsRail'
import { StatsSection } from './stats/StatsSection'
import { LazyRewind } from './rewind/LazyRewind'
import {
  previousRange,
  rangeLabel,
  resolveRange,
  type RangePreset,
} from './stats/StatsRange'
import { STATS_SECTIONS, type StatsSectionKey } from './stats/sectionList'
import ReadingSection from './stats/sections/ReadingSection'
import type { StatsSectionProps } from './stats/sections/types'

const RhythmSection = retryableLazy(() => import('./stats/sections/RhythmSection'))
const TasteSection = retryableLazy(() => import('./stats/sections/TasteSection'))
const HabitsSection = retryableLazy(() => import('./stats/sections/HabitsSection'))
const LibrarySection = retryableLazy(() => import('./stats/sections/LibrarySection'))
const ProgressSection = retryableLazy(() => import('./stats/sections/ProgressSection'))

const SECTION_COMPONENTS: Record<StatsSectionKey, ComponentType<StatsSectionProps>> = {
  reading: ReadingSection,
  rhythm: RhythmSection,
  taste: TasteSection,
  habits: HabitsSection,
  library: LibrarySection,
  progress: ProgressSection,
}

/**
 * Defers mounting below-the-fold Stats sections until after the first frame paints (or when they
 * near the viewport), so opening Stats only pays for the visible Reading section on the first
 * frame without waiting on a multi-second timer. Going Back mounts them all at once: one growing
 * in later above the restored offset would move it.
 */
export function DeferredStatsSection({
  index,
  children,
}: {
  index: number
  children: ReactNode
}) {
  const [ready, setReady] = useState(() => index === 0 || pendingScrollRestore() !== null)
  const hostRef = useRef<HTMLDivElement>(null)

  useLayoutEffect(() => {
    if (ready) return
    if (pendingScrollRestore() === null) return onScrollRestored(() => setReady(true))
    setReady(true)
  }, [ready])

  useEffect(() => {
    if (ready) return
    let cancelled = false
    const mount = () => {
      if (cancelled) return
      setReady(true)
    }

    const el = hostRef.current
    let observer: IntersectionObserver | null = null
    if (el && typeof IntersectionObserver !== 'undefined') {
      observer = new IntersectionObserver(
        (entries) => {
          if (entries.some((e) => e.isIntersecting)) {
            mount()
            observer?.disconnect()
          }
        },
        { rootMargin: '300px 0px' },
      )
      observer.observe(el)
    }

    let raf1 = 0
    let raf2 = 0
    let idleId = 0
    raf1 = window.requestAnimationFrame(() => {
      if (cancelled) return
      if (typeof window.requestIdleCallback === 'function') {
        idleId = window.requestIdleCallback(mount, { timeout: 100 })
      } else {
        raf2 = window.requestAnimationFrame(mount)
      }
    })

    return () => {
      cancelled = true
      observer?.disconnect()
      if (raf1) window.cancelAnimationFrame(raf1)
      if (raf2) window.cancelAnimationFrame(raf2)
      if (idleId && typeof window.cancelIdleCallback === 'function') {
        window.cancelIdleCallback(idleId)
      }
    }
  }, [ready])

  if (!ready) {
    return (
      <div ref={hostRef} style={{ minHeight: 280 }}>
        <Skeleton h={260} radius="md" />
      </div>
    )
  }

  return <Suspense fallback={<Skeleton h={260} radius="md" />}>{children}</Suspense>
}

const PICKER_SHOWN_KEY = 'maki.stats.reader-picker'

function readPickerShown(): boolean {
  try {
    return localStorage.getItem(PICKER_SHOWN_KEY) === '1'
  } catch {
    return false
  }
}

function writePickerShown(shown: boolean) {
  try {
    if (shown) localStorage.setItem(PICKER_SHOWN_KEY, '1')
    else localStorage.removeItem(PICKER_SHOWN_KEY)
  } catch {
    // Storage can be unavailable; the picker then arrives without a held place, as before.
  }
}

const ABOUT_READING: ReadonlySet<StatsSectionKey> = new Set<StatsSectionKey>(['rhythm', 'taste', 'habits'])

/**
 * The Stats page shell: who is being looked at, which window, and the Rewind launcher. Each
 * section fetches its own data; Library is the one that is not per-reader.
 */
export default function StatsPage() {
  const { t, i18n } = useLingui()
  const renderLabel = useLabel()
  const currentYear = new Date().getFullYear()

  const { me, singleUser } = useAuth()
  const isAdmin = me?.isAdmin ?? false
  const usersQuery = useUsers(isAdmin)
  const users = usersQuery.data
  const showPicker = isAdmin && !!users && users.length > 1
  // Whether this browser last saw more than one reader, so the picker's place is held while the
  // list loads instead of Play Rewind sliding over when it lands.
  const [pickerLastTime] = useState(() => readPickerShown())
  useEffect(() => {
    if (users) writePickerShown(showPicker)
  }, [users, showPicker])
  // undefined means "me", which is what every endpoint defaults to. Only an admin can set it, and
  // the server re-checks that. This picker is cosmetic like every other permission check here.
  const [viewUserId, setViewUserId] = usePageState<number | undefined>(STATS_READER, undefined)

  const { data: years } = useActivityYears(viewUserId)
  const yearOptions = (years?.length ? years : [currentYear]).map(String)
  const earliestYear = years?.length ? Math.min(...years) : currentYear

  const [preset, setPreset] = usePageState<RangePreset>('stats:period', '30d')
  const [year, setYear] = usePageState('stats:year', currentYear)
  const [month, setMonth] = usePageState<number | null>('stats:month', null)

  const range = useMemo(
    () => resolveRange(preset, year, month, earliestYear),
    [preset, year, month, earliestYear],
  )
  const previous = useMemo(() => previousRange(preset, range), [preset, range])
  // rangeLabel reads the catalogue when it runs, so the locale has to be a dependency.
  const windowLabel = useMemo(
    () => rangeLabel(preset, year, month),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [preset, year, month, i18n.locale],
  )

  // Rewind plays a calendar year, never the page's range: "the last 90 days" is not a retrospective.
  // It follows the year drill-down when that is what is on screen.
  const [rewindWanted, setRewindWanted] = useState(false)
  const [rewindReady, setRewindReady] = useState(false)
  const playRef = useRef<HTMLButtonElement>(null)
  // The list of years counts additions too, so the year that just ended can turn out to have nothing to play.
  const [emptyYear, setEmptyYear] = useState<number | null>(null)
  const rewindYear = preset === 'year' ? year : yearToPlay(years?.filter((y) => y !== emptyYear))
  const passesOver = preset !== 'year' && rewindYear !== currentYear && years?.includes(currentYear) === true
  const {
    data: rewind,
    isLoadingError: rewindFailed,
    refetch: refetchRewind,
  } = useRewind(rewindYear, viewUserId === undefined && (rewindWanted || (preset === 'year' && month === null)))
  const nothingRead = rewind !== undefined && rewind.reads.length === 0
  const closeRewind = () => {
    setRewindWanted(false)
    setRewindReady(false)
  }
  if (rewindWanted && nothingRead && passesOver) setEmptyYear(rewindYear)
  else if (rewindWanted && (rewindFailed || nothingRead)) closeRewind()
  const saveRewind = useSaveRewindCard()

  // Subscribe to the active window's queries (deduplicated with Reading/Rhythm/Taste sections) so
  // switching ranges dims stale data smoothly instead of looking frozen until the new payload lands.
  const activityQuery = useActivityStats(range.from, range.to, viewUserId)
  const insightsQuery = useStatsInsights(
    range.from,
    range.to,
    viewUserId,
    activityQuery.data?.readTrackingAvailable !== false,
  )
  const rangeStale = activityQuery.isPlaceholderData || insightsQuery.isPlaceholderData

  const showMonth = (pickedYear: number, pickedMonth: number) => {
    setPreset('year')
    setYear(pickedYear)
    setMonth(pickedMonth)
  }
  const onRange = (next: RangePreset, nextYear?: number) => {
    if (nextYear !== undefined) {
      setYear(nextYear)
      setMonth(null)
    }
    setPreset(next)
  }
  const sectionProps: StatsSectionProps = {
    userId: viewUserId,
    range,
    previous,
    preset,
    windowLabel,
    onMonth: showMonth,
    earliestYear,
    onRange,
  }
  const windowedSections = new Set<StatsSectionKey>(['reading', 'rhythm', 'taste'])
  // With no reading at all Reading says so for the three sections that are about it too.
  const without = activityQuery.data?.readTrackingAvailable === false ? ABOUT_READING : undefined

  const phone = usePhoneWidth()
  const readerOptions = (showPicker ? users : [])
    .filter((u) => !u.pendingSetup)
    .map((u) => ({ value: String(u.id), label: u.displayName || u.userName }))
  const reader = viewUserId === undefined ? String(me?.id ?? '') : String(viewUserId)
  const pickReader = (v: string | null) => setViewUserId(v && Number(v) !== me?.id ? Number(v) : undefined)
  const rangeProps = {
    preset,
    onPresetChange: setPreset,
    year,
    onYearChange: setYear,
    month,
    onMonthChange: setMonth,
    yearOptions,
    pending: rangeStale,
  }

  return (
    <SurfaceFrame pageStyle="editorial">
      <LazyOverlay
        open={rewindWanted && rewind !== undefined}
        onFailed={() => {
          LazyRewind.reset()
          closeRewind()
        }}
      >
        {() =>
          rewindWanted && rewind ? (
            <LazyRewind
              data={rewind}
              back="stats"
              origin={{
                rect: () => playRef.current?.getBoundingClientRect() ?? null,
                radius: playRef.current ? parseFloat(getComputedStyle(playRef.current).borderTopLeftRadius) : 0,
                opener: () => playRef.current,
              }}
              onReady={() => setRewindReady(true)}
              onLeave={(page, watched) =>
                saveRewind.mutate({ year: rewindYear, page: page ?? undefined, watched: watched || undefined })
              }
              onClosed={closeRewind}
            />
          ) : null
        }
      </LazyOverlay>

      <PageHeader
        title={<Trans>Stats</Trans>}
        actions={
          phone ? (
            <RangeMenu
              {...rangeProps}
              readers={
                showPicker
                  ? {
                      value: reader,
                      options: readerOptions,
                      onChange: pickReader,
                      name: readerOptions.find((r) => r.value === reader)?.label,
                  }
                  : undefined
              }
            />
          ) : (
            <>
              {isAdmin && pickerLastTime && usersQuery.isLoading && (
                <Skeleton h={36} w={180} radius="sm" aria-hidden />
              )}
              {showPicker && (
                <Select
                  data={readerOptions}
                  value={reader}
                  onChange={pickReader}
                  w={180}
                  size="sm"
                leftSection={<IconUser size={16} />}
                aria-label={t`Reader`}
              />
            )}
            </>
          )
        }
        // Written in the second person, so it only plays for the signed-in reader's own year.
        items={
          viewUserId === undefined
            ? [
                {
                  id: 'rewind',
                  label: phone ? t`Rewind` : t`Play Rewind`,
                  title: t`Play the ${rewindYear} retrospective`,
                  icon: IconPlayerPlay,
                  primary: true,
                  phone: 'button',
                  ref: playRef,
                  disabled: !(years ? years.includes(rewindYear) : rewind),
                  reason: nothingRead && !passesOver ? t`You read nothing in ${rewindYear}` : undefined,
                  loading: rewindWanted && !rewindReady,
                  onClick: async () => {
                    LazyRewind.preload()
                    setRewindWanted(true)
                    if (rewind) return
                    const { data } = await refetchRewind()
                    if (data?.reads.length === 0 && !passesOver) notifications.show({ message: t`You read nothing in ${rewindYear}` })
                  },
                },
              ]
            : undefined
        }
      />

      <StatsRail without={without} end={phone ? undefined : <RangeControl {...rangeProps} size="xs" />} />

      <div className="stats-layout">
        {STATS_SECTIONS.map((s, idx) => {
          const Section = SECTION_COMPONENTS[s.key]
          const everyone = s.railChip && !singleUser ? renderLabel(s.railChip) : undefined
          return (
            <StatsSection
              key={s.key}
              sectionKey={s.key}
              icon={s.icon}
              title={renderLabel(s.label)}
              scope={s.key === 'habits' ? t`All time` : everyone}
              stale={rangeStale && windowedSections.has(s.key)}
            >
              {s.key === 'reading' ? (
                <Section {...sectionProps} />
              ) : without?.has(s.key) ? null : (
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
