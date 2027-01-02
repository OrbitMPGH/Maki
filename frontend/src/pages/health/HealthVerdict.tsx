import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { Button, Collapse, Skeleton, Title, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useHealthData, type HealthArea, type HealthAreaId, type HealthAreas, type HealthCheck } from '../../api/health'
import { NEEDS_YOU_KEY, type NeedsYouEntry } from '../../api/needsYou'
import { IconBrandMark } from '../../components/IconBrandMark'
import { describeNeedsYou } from '../../components/needsYou/describe'
import { useNeedsYouWords } from '../../components/needsYou/useNeedsYouWords'
import { FigureStrip, type Figure } from '../../components/ui/FigureStrip'
import { ListError } from '../../components/ui/ListState'
import { MetaList } from '../../components/ui/MetaList'
import { Panel } from '../../components/ui/Panel'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { readStored, writeStored } from '../../components/ui/viewPrefs'
import { formatBytes, formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { areasKey, pageKey, splitAreas, verdictOf, worstState, type Verdict } from '../../lib/healthAreas'
import { IconChevronDown, IconChevronRight, IconCircleCheck, IconClock, IconRefresh } from '../../lib/icons'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { AREA_STATES, AREAS } from './areaWords'
import { NextRun } from './ScheduledPanel'

const AREA_IDS = Object.keys(AREAS) as HealthAreaId[]

/**
 * The areas of the same moment as the lists under them. The three come from calls of their own, and Needs you
 * holds a new entry back while someone reads further down, so an answer that knows of other problems than the
 * page shows waits until the page shows them too.
 */
function useAreas(active: boolean, needs: NeedsYouEntry[] | undefined, checks: HealthCheck[] | undefined) {
  const queryClient = useQueryClient()
  const query = useHealthData<HealthAreas>('/areas', active, (data) => (data && (data.checking || !data.checkedAt) ? 3000 : 30_000))
  const { data, refetch } = query
  const page = needs && checks ? pageKey(needs, checks) : null
  const theirs = data ? areasKey(data) : null
  const [shown, setShown] = useState<{ areas: HealthAreas; needs: number }>()
  if (data && needs && page === theirs && (shown?.areas !== data || shown.needs !== needs.length)) {
    setShown({ areas: data, needs: needs.length })
  }

  // The page moved on: someone settled or hid something, and the counts of the group say so first.
  const counts = page && needs ? page + needs.map((entry) => entry.count).join() : null
  const asked = useRef(counts)
  useEffect(() => {
    if (counts === null || asked.current === counts) return
    const first = asked.current === null
    asked.current = counts
    if (!first) void refetch()
  }, [counts, refetch])

  // Not of the same moment, and the first answers can't say which is the older: a check may have run since the
  // page asked, or since the areas did.
  const behind = theirs !== null && page !== null && page !== theirs
  useEffect(() => {
    if (!behind) return
    void refetch({ cancelRefetch: false })
    void queryClient.invalidateQueries({ queryKey: ['health-workspace', ''], exact: true })
    void queryClient.invalidateQueries({ queryKey: [...NEEDS_YOU_KEY, 'list', 'health'] })
  }, [behind, theirs, queryClient, refetch])

  return { query, shown }
}

/** What a cell counts, in words for under its number. */
function useFigureWords() {
  const { t } = useLingui()
  return (area: HealthArea): { value: number | string; hint: ReactNode } => {
    const value = area.value ?? 0
    switch (area.figure) {
      case 'noSource':
        return { value, hint: <Plural value={value} one="series without a source" other="series without a source" /> }
      case 'series':
        return { value, hint: <Plural value={value} one="series" other="series" /> }
      case 'openFiles':
        return { value, hint: <Plural value={value} one="file with a problem" other="files with a problem" /> }
      case 'onHold':
        return { value, hint: <Plural value={value} one="file waits for its folder" other="files wait for their folder" /> }
      case 'copies':
        return { value, hint: <Plural value={value} one="file with a second copy" other="files with a second copy" /> }
      case 'files':
        return { value, hint: <Plural value={value} one="file checked" other="files checked" /> }
      case 'free': {
        const drive = area.name ?? ''
        return { value: formatBytes(value), hint: <Trans>free on {drive}</Trans> }
      }
      case 'unknown':
        return { value: '-', hint: <Trans>free space unknown</Trans> }
      case 'answered': {
        const total = area.total ?? 0
        if (total === 0) return { value: 0, hint: <Trans>services set up</Trans> }
        const answered = formatNumber(value)
        const all = formatNumber(total)
        return { value: t`${answered} of ${all}`, hint: <Trans>answered</Trans> }
      }
      case 'failed':
        return { value, hint: <Trans>failed</Trans> }
      case 'finished':
        return { value, hint: <Trans>finished in 30 days</Trans> }
      case 'failedJobs':
        return { value, hint: <Trans>failed on their last run</Trans> }
      case 'ranJobs':
        return { value, hint: <Trans>ran without an error</Trans> }
    }
  }
}

/** Where pressing a cell leads, and the verb it shows. */
export type AreaTarget = { action: string } & ({ to: string } | { onPress: () => void })

/** A label, its state and its figure on one line. The whole line leads where the cell would. */
function AreaRow({ area, target }: { area: HealthArea; target: AreaTarget }) {
  const renderLabel = useLabel()
  const { value, hint } = useFigureWords()(area)
  const { label, icon: AreaIcon } = AREAS[area.id]
  const state = AREA_STATES[area.state]
  const StateIcon = state.icon
  const content = (
    <>
      <AreaIcon size={16} className="health-area-icon" aria-hidden />
      <span className="health-area-label">{renderLabel(label)}</span>
      <StateIcon size={16} style={{ color: state.color }} aria-hidden />
      <VisuallyHidden>{renderLabel(state.label)}</VisuallyHidden>
      <span className="health-area-figure">
        <b className="tnum">{typeof value === 'number' ? formatNumber(value) : value}</b> {hint}
      </span>
      <VisuallyHidden>, {target.action}</VisuallyHidden>
      <IconChevronRight size={16} className="health-area-arrow" aria-hidden />
    </>
  )
  return 'to' in target ? (
    <Link to={target.to} className="health-area">
      {content}
    </Link>
  ) : (
    <UnstyledButton className="health-area" onClick={target.onPress}>
      {content}
    </UnstyledButton>
  )
}

const LINES_KEY = 'health-area-lines'
const LINES = ['1', '2', '3', '4', '5', '6'] as const

/** On a phone only the areas with something to look at stand open. The others are one line that opens. */
function AreaRows({ areas, target }: { areas: HealthArea[] | undefined; target: (area: HealthArea) => AreaTarget }) {
  const [open, setOpen] = useState(false)
  const id = useId()
  const { trouble, rest } = splitAreas(areas ?? [])
  const lines = String(trouble.length + (rest.length > 0 ? 1 : 0))
  useEffect(() => {
    if (areas) writeStored(LINES_KEY, lines)
  }, [areas, lines])

  // As many lines as last time, or as many as usual, so what stands below doesn't move when the answer comes.
  if (!areas)
    return (
      <div className="health-areas" aria-hidden>
        {Array.from({ length: Number(readStored(LINES_KEY, LINES, '3')) }, (_, i) => (
          <div key={i} className="health-area">
            <Skeleton h={12} w={`${70 - i * 6}%`} />
          </div>
        ))}
      </div>
    )
  const fine = rest.filter((area) => area.state === 'fine').length
  const unchecked = rest.length - fine
  return (
    <div className="health-areas">
      {trouble.map((area) => (
        <AreaRow key={area.id} area={area} target={target(area)} />
      ))}
      {rest.length > 0 && (
        <>
          <UnstyledButton className="health-area" aria-expanded={open} aria-controls={id} onClick={() => setOpen((now) => !now)}>
            {fine > 0 ? (
              <IconCircleCheck size={16} color="var(--ok)" aria-hidden />
            ) : (
              <IconClock size={16} color="var(--ink-3)" aria-hidden />
            )}
            <MetaList
              inline
              items={[
                fine > 0 && <Plural key="fine" value={fine} one="# area is fine" other="# areas are fine" />,
                unchecked > 0 && (
                  <Plural key="unchecked" value={unchecked} one="# area is not checked yet" other="# areas are not checked yet" />
                ),
              ]}
            />
            <IconChevronDown
              size={16}
              className="health-area-arrow health-disclosure-chevron"
              data-open={open || undefined}
              aria-hidden
            />
          </UnstyledButton>
          <Collapse expanded={open} id={id}>
            {rest.map((area) => (
              <AreaRow key={area.id} area={area} target={target(area)} />
            ))}
          </Collapse>
        </>
      )}
    </div>
  )
}

const MOOD = { broken: 'asking', look: 'asking', hold: 'asleep', unchecked: 'asleep', fine: 'pleased' } as const

/** The one sentence Health opens on, and under it what was looked at, one cell per area. On a phone those are rows. */
export function HealthVerdict({
  active,
  overview,
  needsYou,
  drawn,
  refresh,
  target,
}: {
  active: boolean
  overview: { data: { checks: HealthCheck[] } | undefined; isError: boolean; error: unknown; refetch: () => unknown }
  needsYou: { data: unknown; isError: boolean; error: unknown; refetch: () => unknown; isFetching: boolean }
  /** What the Needs you group shows right now. */
  drawn: NeedsYouEntry[] | undefined
  refresh: { run: () => void; pending: boolean }
  target: (area: HealthArea) => AreaTarget
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const words = useNeedsYouWords()
  const figureWords = useFigureWords()
  const phone = usePhoneWidth()
  const { query, shown } = useAreas(active, drawn, overview.data?.checks)

  const broken = [query, overview, needsYou].find((q) => q.isError && !q.data)
  if (!shown && broken) {
    return (
      <div className="health-verdict-error">
        <ListError
          title={t`Couldn't load the state of the server`}
          error={broken.error}
          onRetry={broken.refetch}
          retrying={query.isFetching || needsYou.isFetching}
        />
      </div>
    )
  }

  const areas = shown?.areas
  const checking = refresh.pending || (areas?.checking ?? false)
  // Without a new answer about the areas the group is what is known.
  const needs = query.isError ? (drawn?.length ?? 0) : (shown?.needs ?? 0)
  const verdict = areas && verdictOf(areas, needs, checking)
  const first = verdict === 'needs' ? drawn?.[0] : undefined
  const start = first && describeNeedsYou(first, words).short
  const headline: Record<Verdict, ReactNode> = {
    needs: <Plural value={needs} one="# thing needs you" other="# things need you" />,
    open: <Trans>Nothing needs you</Trans>,
    fine: <Trans>Everything works</Trans>,
    checking: <Trans>Checking</Trans>,
    unchecked: <Trans>Not checked yet</Trans>,
  }

  return (
    <Panel p={0} className="health-verdict" aria-busy={!areas || undefined}>
      <div className="health-verdict-head">
        <span className="brand-mark empty-state-mark">
          <IconBrandMark mood={!areas || verdict === 'checking' ? 'awake' : MOOD[worstState(areas.areas)]} size={40} />
        </span>
        <div className="health-verdict-words">
          {verdict ? (
            <Title order={2} className="health-verdict-title">
              {headline[verdict]}
            </Title>
          ) : (
            <Skeleton h={22} w={208} my={3} />
          )}
          {areas ? (
            <MetaList
              className="health-verdict-line"
              items={[
                start && <span key="start">{t`Start with: ${start}`}</span>,
                verdict === 'open' && worstState(areas.areas) !== 'hold' && (
                  <span key="open">
                    <Trans>Some checks are worth a look</Trans>
                  </span>
                ),
                checking && verdict !== 'checking' ? (
                  <span key="now">
                    <Trans>Checking now</Trans>
                  </span>
                ) : (
                  areas.checkedAt && (
                    <span key="last">
                      <Trans>
                        Checked <TimeAgo value={areas.checkedAt} />
                      </Trans>
                    </span>
                  )
                ),
                !checking && areas.nextCheckAt && (
                  <span key="next">
                    <Trans>
                      Next check <NextRun at={areas.nextCheckAt} />
                    </Trans>
                  </span>
                ),
              ]}
            />
          ) : (
            <>
              <Skeleton h={12} w={288} maw="100%" mt={7} mb={3} />
              {phone && <Skeleton h={12} w={176} mt={9} mb={3} />}
            </>
          )}
        </div>
        {verdict === 'unchecked' && (
          <Button variant="default" leftSection={<IconRefresh size={16} />} onClick={refresh.run}>
            <Trans>Check now</Trans>
          </Button>
        )}
      </div>
      {phone ? (
        <AreaRows areas={areas?.areas} target={target} />
      ) : (
        <FigureStrip
          flush
          className="health-figures"
          loading={!areas}
          figures={AREA_IDS.map((id): Figure => {
            const area = areas?.areas.find((a) => a.id === id)
            const label = renderLabel(AREAS[id].label)
            const { icon, ...state } = AREA_STATES[area?.state ?? 'unchecked']
            const status = { icon: AREAS[id].icon, signal: { icon, color: state.color, label: renderLabel(state.label) } }
            if (!area) return { label, status, value: 0, hint: '\u00a0' }
            // A zero says something here too, and what it is about is a press away.
            return { label, status, zero: false, ...figureWords(area), ...target(area) }
          })}
        />
      )}
    </Panel>
  )
}
