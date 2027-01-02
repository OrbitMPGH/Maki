import { Stack } from '@mantine/core'
import { useEffect, useState, type ReactNode, type RefObject } from 'react'
import { useLocation } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import type { HealthArea, HealthAreaId, HealthOverview } from '../../api/health'
import { useNeedsYou, type NeedsYouEntry } from '../../api/needsYou'
import { NeedsYouGroup } from '../../components/needsYou/NeedsYouGroup'
import { WorkColumns } from '../../components/ui/WorkColumns'
import { placeOf } from '../../lib/healthAreas'
import { checkIdsOf } from '../../lib/healthHide'
import { useTabState } from '../../lib/tabStage'
import { AffectedSeries, AllChecksButton, ChecksWindow, HideMenu, OpenChecks } from './ChecksPanel'
import { useHide } from './useHide'
import { HealthVerdict, type AreaTarget } from './HealthVerdict'
import { RunningPanel } from './RunningPanel'
import { JobsWindow, UpNextPanel } from './ScheduledPanel'
import { FixedPanel } from './FixedPanel'
import { CachePanel } from './CachePanel'

const NO_NEEDS: NeedsYouEntry[] = []

/** The verdict, what needs someone with the checks nobody can settle, and beside it what the server does by itself. */
export function OverviewTab({
  checksRef,
  overview,
  run,
  refresh,
  notes,
  showChecks,
  showOpenFiles,
}: {
  /** Where the Library cell leads. */
  checksRef: RefObject<HTMLDivElement | null>
  overview: {
    data: HealthOverview | undefined
    isPending: boolean
    isError: boolean
    error: unknown
    refetch: () => unknown
  }
  run: (path: string, body?: object) => void
  refresh: { run: () => void; pending: boolean }
  /** What the last scan could not look at. */
  notes: ReactNode
  showChecks: () => void
  showOpenFiles: () => void
}) {
  const { t } = useLingui()
  const { pathname, search } = useLocation()
  const active = useTabState() !== 'gone'
  // What the group draws, so the checks under it are the ones it leaves out. It can hold back a new one.
  const needsYou = useNeedsYou('health', active)
  const [drawn, setDrawn] = useState<NeedsYouEntry[] | undefined>(needsYou.data)
  const needs = drawn ?? NO_NEEDS
  const checks = overview.data?.checks ?? []
  const hide = useHide(checks)

  // The area stays while its window closes, or the title would change on the way out.
  const [area, setArea] = useState<HealthAreaId | null>(null)
  const [open, setOpen] = useState<'checks' | 'jobs' | null>(null)
  const close = () => setOpen(null)
  const showArea = (next: HealthAreaId | null) => {
    setArea(next)
    setOpen('checks')
  }
  // A link in a window may lead to another tab of this page, which would open behind it.
  useEffect(() => setOpen(null), [pathname, search])

  const target = (cell: HealthArea): AreaTarget => {
    switch (placeOf(cell)) {
      case 'group':
        return { action: t`Go to checks`, onPress: showChecks }
      case 'library':
        return { action: t`Open library`, to: '/library' }
      case 'files':
        return { action: t`Show files`, onPress: showOpenFiles }
      case 'repairs':
        return { action: t`Show the repairs`, to: '/health?tab=repairs' }
      case 'queue':
        return { action: t`Show in queue`, to: '/activity#queue' }
      case 'activity':
        return { action: t`Go to Activity`, to: '/activity' }
      case 'jobs':
        return { action: t`Show jobs`, onPress: () => setOpen('jobs') }
      case 'checks':
        return { action: t`Show checks`, onPress: () => showArea(cell.id) }
    }
  }
  const allChecks = <AllChecksButton onClick={() => showArea(null)} />

  return (
    <>
      <HealthVerdict active={active} overview={overview} needsYou={needsYou} drawn={drawn} refresh={refresh} target={target} />
      {notes}
      <WorkColumns
        side={
          <Stack gap="xl">
            <RunningPanel />
            <UpNextPanel onAll={() => setOpen('jobs')} />
            <FixedPanel active={active} />
            <CachePanel />
          </Stack>
        }
      >
        <div ref={checksRef} className="health-figure-target">
          <NeedsYouGroup
            area="health"
            onEntries={setDrawn}
            action={allChecks}
            firstAtOnce
            renderEnd={(entry) => {
              const ids = checkIdsOf(entry)
              return ids.length > 0 && <HideMenu onHide={(how) => hide(ids, how, `needs:${entry.id}`)} />
            }}
            renderBelow={(entry) =>
              entry.kind === 'source-failing' && typeof entry.facts.source === 'string' ? (
                <AffectedSeries source={entry.facts.source} progress />
              ) : null
            }
          />
          {/* The verdict above says that they could not be loaded. */}
          {!(overview.isError && !overview.data) && (
            <OpenChecks
              checks={checks}
              needs={needs}
              loading={overview.isPending || (!drawn && needsYou.failureCount === 0)}
              allChecks={allChecks}
              run={run}
              hide={hide}
            />
          )}
        </div>
      </WorkColumns>
      <ChecksWindow opened={open === 'checks'} onClose={close} area={area} checks={checks} run={run} hide={hide} />
      <JobsWindow opened={open === 'jobs'} onClose={close} />
    </>
  )
}
