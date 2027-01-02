import { errorText } from '../api/errorText'
import { scrobbleOAuthErrorLabel, scrobbleOAuthTrackerName } from '../api/scrobbleOAuth'
import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { Box, Button, Collapse, Group, ScrollArea, Skeleton, Stack, Table, Text, TextInput, UnstyledButton } from '@mantine/core'
import {
  IconAlertOctagon,
  IconAlertTriangle,
  IconChevronDown,
  IconCircleCheck,
  IconClock,
  IconHistory,
  IconLink,
  IconLinkOff,
  IconListDetails,
  IconPlayerPause,
  IconPlus,
  IconRefresh,
  IconSettings,
  IconUserQuestion,
  type Icon,
} from '../lib/icons'
import { isOwnTracker, mainLineTrackers, trackerState } from '../lib/trackerState'
import { notifications } from '../lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { Link, useSearchParams } from 'react-router-dom'
import { useAuth } from '../auth/AuthProvider'
import { PageHeader } from '../components/ui/PageHeader'
import { NeedsYouGroup } from '../components/needsYou/NeedsYouGroup'
import { SectionHeader } from '../components/ui/SectionHeader'
import { SeriesLine } from '../components/ui/SeriesLine'
import { SkeletonSwap } from '../components/ui/SkeletonSwap'
import { EmptyState } from '../components/ui/EmptyState'
import { Panel } from '../components/ui/Panel'
import { TableSkeleton } from '../components/ui/TableSkeleton'
import { statusToken, trackerStatusVisual } from '../components/ui/status'
import { StatusDot } from '../components/ui/StatusDot'
import { useLabel } from '../i18n-context'
import { TagChip } from '../components/ui/TagChip'
import { relativeTime } from '../components/ui/time'
import { readStored, writeStored } from '../components/ui/viewPrefs'
import {
  useScrobbleAuthStart,
  useScrobbleDisconnect,
  useScrobbleIgnore,
  useScrobbleMatch,
  useScrobbleStanding,
  useScrobbleStatus,
  useScrobbleSyncNow,
  type ScrobbleConnection,
  type ScrobbleSyncRow,
  type ScrobbleStatus,
  type ScrobbleUnmatchedItem,
  type TrackerStanding,
} from '../api/hooks'
import { formatDateTime, formatNumber, formatTime } from '../format'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { MetadataSiteIcon } from '../components/MetadataSiteIcon'
import { TimeAgo } from '../components/ui/TimeAgo'
import { Callout } from '../components/ui/Callout'
import { ListError } from '../components/ui/ListState'
import { Tooltip } from '../components/ui/Tooltip'
import { Menu } from '../components/ui/Menu'
import { Modal } from '../components/ui/Modal'
import { ModalHeading } from '../components/ui/ModalShell'
import { MODAL_SIZE } from '../components/ui/modalSizes'
import { OverflowButton } from '../components/ui/OverflowButton'
import { ProgressBar } from '../components/ui/ProgressBar'
import { WorkColumns } from '../components/ui/WorkColumns'
import { usePhoneWidth } from '../lib/phoneWidth'

const TRACKER_SETTINGS = '/settings?tab=integrations&s=scrobbling'
const KAVITA_SETTINGS = '/settings?tab=integrations&s=kavita'

/** "Next in 26 minutes", or "Due now" once the time has passed, with the full time on hover. */
function NextSync({ at }: { at: string }) {
  const { t } = useLingui()
  const left = new Date(at).getTime() - Date.now()
  const when = left < 60_000 ? t`in under a minute` : relativeTime(at)
  return (
    <span data-tip={formatDateTime(at)} data-tip-delay={300}>
      {left <= 0 ? <Trans>Due now</Trans> : <Trans>Next {when}</Trans>}
    </span>
  )
}

/** A yes or no the page's shape depends on, as it was last time until the server has answered. */
function useRemembered(key: string, value: boolean | undefined): boolean {
  useEffect(() => {
    if (value !== undefined) writeStored(key, value ? 'yes' : 'no')
  }, [key, value])
  return value ?? readStored(key, ['yes', 'no'], 'no') === 'yes'
}

/** Appends a counter only to keys that collide, so a unique key never carries a positional suffix. */
function dedupeKeys(keys: string[]): string[] {
  const seen = new Map<string, number>()
  return keys.map((key) => {
    const count = (seen.get(key) ?? 0) + 1
    seen.set(key, count)
    return count === 1 ? key : `${key}#${count}`
  })
}

type SyncOutcome = { chapter: number; volume: number; status: string | null; services: string[] }

/**
 * One entry per series, newest first. The result most trackers share is the series' main line; any
 * tracker that landed somewhere else, or failed, is listed under it as an exception. The rows are
 * already one per series and tracker (sync state, not history), so nothing older is dropped.
 */
function groupBySeries(rows: ScrobbleSyncRow[], connections: ScrobbleConnection[]) {
  const order = (service: string) => connections.findIndex((c) => c.service === service)
  const byOrder = (a: string, b: string) => order(a) - order(b)
  const groups = new Map<
    string,
    {
      title: string
      at: string
      seriesId: number | null
      coverUrl: string | null
      seen: Set<string>
      outcomes: Map<string, SyncOutcome>
      failures: ScrobbleSyncRow[]
    }
  >()
  for (const r of rows) {
    const groupKey = r.seriesId === null ? `title:${r.title}` : `series:${r.seriesId}`
    let group = groups.get(groupKey)
    if (!group) {
      group = {
        title: r.title,
        at: r.at,
        seriesId: r.seriesId,
        coverUrl: r.coverUrl,
        seen: new Set(),
        outcomes: new Map(),
        failures: [],
      }
      groups.set(groupKey, group)
    }
    if (group.seen.has(r.service)) continue
    group.seen.add(r.service)
    if (r.error) {
      group.failures.push(r)
      continue
    }
    const key = `${r.chapter}|${r.volume}|${r.status ?? ''}`
    const outcome = group.outcomes.get(key)
    if (outcome) outcome.services.push(r.service)
    else group.outcomes.set(key, { chapter: r.chapter, volume: r.volume, status: r.status, services: [r.service] })
  }
  // Trackers in the Connections order everywhere, so the same icons sit in the same place row to row.
  return [...groups.entries()].map(([key, { title, at, seriesId, coverUrl, outcomes, failures }]) => {
    const lines = [...outcomes.values()]
    for (const line of lines) line.services.sort(byOrder)
    lines.sort((a, b) => b.chapter - a.chapter || byOrder(a.services[0], b.services[0]))
    const main = lines.reduce<SyncOutcome | null>(
      (best, line) => (!best || line.services.length > best.services.length ? line : best),
      null,
    )
    failures.sort((a, b) => byOrder(a.service, b.service))
    return { key, title, at, seriesId, coverUrl, main, others: lines.filter((line) => line !== main), failures }
  })
}

/** Brand glyph and colour per tracker, keyed by the scrobble service name. */
const TRACKER_ICONS: Record<string, { site: string; monogram: string; color: string }> = {
  anilist: { site: 'anilist', monogram: 'AL', color: 'var(--mantine-color-blue-5)' },
  mal: { site: 'myanimelist', monogram: 'MAL', color: 'var(--mantine-color-indigo-4)' },
  kitsu: { site: 'kitsu', monogram: 'KI', color: 'var(--mantine-color-orange-5)' },
  mangabaka: { site: 'mangabaka', monogram: 'MB', color: 'var(--mantine-color-orange-5)' },
  mangaupdates: { site: 'mangaupdates', monogram: 'MU', color: 'var(--mantine-color-grape-5)' },
  kavita: { site: 'kavita', monogram: 'K', color: 'var(--mantine-color-teal-5)' },
}

function TrackerIcon({ service, size = 14 }: { service: string; size?: number }) {
  const icon = TRACKER_ICONS[service] ?? {
    site: service,
    monogram: service.slice(0, 2).toUpperCase(),
    color: 'var(--ink-3)',
  }
  return (
    <span className="scrobble-tracker-icon" style={{ color: icon.color }} aria-hidden>
      <MetadataSiteIcon site={icon.site} monogram={icon.monogram} size={size} />
    </span>
  )
}

/** A row of tracker icons, each named on hover and to a screen reader. One in `without` got nothing and is pale. */
function TrackerMarks({
  services,
  without,
  connections,
}: {
  services: string[]
  without?: ReadonlySet<string>
  connections: ScrobbleConnection[]
}) {
  const { t } = useLingui()
  return (
    <span className="scrobble-marks">
      {services.map((service) => {
        const name = serviceLabel(connections, service)
        const pale = without?.has(service)
        const label = pale ? t`Not sent to ${name}` : name
        return (
          <Tooltip key={service} label={label} openDelay={150}>
            <span className="scrobble-mark" data-pale={pale || undefined} role="img" aria-label={label}>
              <TrackerIcon service={service} size={13} />
            </span>
          </Tooltip>
        )
      })}
    </span>
  )
}

function Progress({ outcome }: { outcome: SyncOutcome }) {
  if (outcome.chapter === 0 && !outcome.volume) {
    return (
      <Text span size="sm" fw={600} c="var(--ink-3)">
        <Trans>Not started</Trans>
      </Text>
    )
  }
  return (
    <Text span size="sm" fw={600}>
      {outcome.volume ? (
        <Trans>
          ch. {outcome.chapter}, vol. {outcome.volume}
        </Trans>
      ) : (
        <Trans>ch. {outcome.chapter}</Trans>
      )}
    </Text>
  )
}

function TrackerStatus({ status }: { status: string }) {
  const renderLabel = useLabel()
  const visual = trackerStatusVisual(status)
  return <StatusDot tone={statusToken(visual.color)}>{renderLabel(visual.label)}</StatusDot>
}

/**
 * Every line shares two columns, what (chapter and status) and who (trackers), so an exception's
 * chapter sits right under the main one and reads as a comparison rather than more text.
 */
function SentResult({
  group,
  trackers,
  connections,
}: {
  group: ReturnType<typeof groupBySeries>[number]
  /** The person's own. One that got nothing of a series stands on its row pale. */
  trackers: ScrobbleConnection[]
  connections: ScrobbleConnection[]
}) {
  const { main, others, failures } = group
  const names = (services: string[]) => services.map((s) => serviceLabel(connections, s)).join(', ')
  const { services, without } = mainLineTrackers(
    trackers.map((c) => c.service),
    {
      main: main?.services ?? [],
      others: others.flatMap((o) => o.services),
      failed: failures.map((r) => r.service),
    },
  )

  return (
    <div className="scrobble-result">
      {main && (
        <div className="scrobble-result-line">
          <span className="scrobble-result-what">
            <Progress outcome={main} />
            {main.status && <TrackerStatus status={main.status} />}
          </span>
          <span className="scrobble-result-who">
            <TrackerMarks services={services} without={without} connections={connections} />
          </span>
        </div>
      )}
      {(others.length > 0 || failures.length > 0) && (
        <ul className="scrobble-exceptions" data-flat={main ? undefined : true}>
          {others.map((o) => {
            const diff = main ? Math.round((main.chapter - o.chapter) * 10) / 10 : 0
            return (
              <li key={o.services.join()} className="scrobble-result-line" data-exception>
                <span className="scrobble-result-what">
                  <Text span size="sm" c="var(--ink-2)">
                    {o.chapter === 0 && !o.volume ? (
                      <Trans>Not started</Trans>
                    ) : o.volume ? (
                      <Trans>
                        ch. {o.chapter}, vol. {o.volume}
                      </Trans>
                    ) : (
                      <Trans>ch. {o.chapter}</Trans>
                    )}
                  </Text>
                  {diff !== 0 && (
                    <Text span size="xs" c="var(--ink-3)">
                      {diff > 0 ? (
                        <Plural value={diff} other="# behind" />
                      ) : (
                        <Plural value={-diff} other="# ahead" />
                      )}
                    </Text>
                  )}
                  {o.status && o.status !== main?.status && <TrackerStatus status={o.status} />}
                </span>
                <span className="scrobble-result-who">
                  <TrackerMarks services={o.services} connections={connections} />
                  <Text span size="sm" c="var(--ink-3)">
                    {names(o.services)}
                  </Text>
                </span>
              </li>
            )
          })}
          {failures.map((r) => (
            <FailureLine key={r.service} service={r.service} error={r.error ?? ''} connections={connections} />
          ))}
        </ul>
      )}
    </div>
  )
}

/**
 * A sync a tracker refused. The tracker's own message is English, technical and often long (an HTTP
 * verb and path, a timestamp), so it waits behind Details instead of filling the row.
 */
function FailureLine({
  service,
  error,
  connections,
}: {
  service: string
  error: string
  connections: ScrobbleConnection[]
}) {
  const [open, setOpen] = useState(false)
  const backOff = backOffText(connections.find((c) => c.service === service)?.backOffUntil)
  return (
    <li className="scrobble-result-line" data-exception>
      <span className="scrobble-result-what">
        <Text span size="sm" fw={600} c="var(--danger-fg)" className="scrobble-not-updated">
          <IconAlertTriangle size={16} aria-hidden />
          <Trans>Not updated</Trans>
        </Text>
      </span>
      <span className="scrobble-result-who">
        <TrackerMarks services={[service]} connections={connections} />
        <Text span size="sm" c="var(--ink-3)">
          {serviceLabel(connections, service)}
        </Text>
        {error && (
          <Button size="compact-xs" variant="default" aria-expanded={open} onClick={() => setOpen((o) => !o)}>
            {open ? <Trans>Hide details</Trans> : <Trans>Details</Trans>}
          </Button>
        )}
      </span>
      {error && (
        <Collapse expanded={open} keepMounted={false} className="scrobble-result-detail-collapse">
          <p className="scrobble-result-detail">
            {error}
            {backOff && <> {backOff}</>}
          </p>
        </Collapse>
      )}
    </li>
  )
}

/**
 * When a tracker that is backing off will be tried again, worked out here from the instant the server
 * sent so the sentence is right however long ago the page loaded. Nothing once the instant has passed.
 */
function backOffText(until: string | null | undefined) {
  if (!until) return null
  const left = new Date(until).getTime() - Date.now()
  if (!(left > 0)) return null
  if (left < 60_000) return <Trans>Rate limited. Retrying soon.</Trans>
  const time = relativeTime(until)
  return <Trans>Rate limited. Retrying {time}.</Trans>
}

/** A tracker's display name from its connection card, falling back to the raw service key. */
function serviceLabel(connections: ScrobbleConnection[] | undefined, service: string): string {
  return connections?.find((c) => c.service === service)?.label ?? service
}

/** Its icon in a tile, its name, and whose account it is. */
function TrackerHead({ connection }: { connection: ScrobbleConnection }) {
  return (
    <>
      <span className="tracker-tile">
        <TrackerIcon service={connection.service} size={24} />
      </span>
      <div className="tracker-names">
        <div className="tracker-name">{connection.label}</div>
        {connection.username && (
          <div className="tracker-account" data-tip={connection.username}>
            {connection.username}
          </div>
        )}
      </div>
    </>
  )
}

/** A tracker on a phone: one line with its state, and the rest of its card when it is pressed. */
function TrackerLine({
  connection,
  state,
  menu,
  children,
}: {
  connection: ScrobbleConnection
  state: ReactNode
  menu: ReactNode
  children: ReactNode
}) {
  const [open, setOpen] = useState(false)
  const more = useId()
  return (
    <div role="listitem" aria-label={connection.label} className="tracker-line">
      <div className="tracker-line-head">
        <UnstyledButton className="tracker-line-button" aria-expanded={open} aria-controls={more} onClick={() => setOpen(!open)}>
          <TrackerIcon service={connection.service} size={20} />
          <span className="tracker-line-what">
            <span className="tracker-name">{connection.label}</span>
            {state}
          </span>
          <IconChevronDown size={16} className="tracker-line-chevron" aria-hidden />
        </UnstyledButton>
        {menu}
      </div>
      <Collapse id={more} expanded={open}>
        <div className="tracker-line-more">{children}</div>
      </Collapse>
    </div>
  )
}

/** Starts the sign-in on the tracker's own site. */
function useConnect(service: string) {
  const start = useScrobbleAuthStart()
  return {
    connecting: start.isPending,
    connect: () =>
      start.mutate(service, {
        onSuccess: (data) => {
          window.location.href = data.url
        },
      }),
  }
}

const STATE_LOOK: Record<ReturnType<typeof trackerState>['kind'], { tone: 'ok' | 'warn' | 'danger' | 'neutral'; icon: Icon }> = {
  'signed-out': { tone: 'danger', icon: IconAlertOctagon },
  refused: { tone: 'danger', icon: IconAlertOctagon },
  failed: { tone: 'warn', icon: IconAlertTriangle },
  'not-found': { tone: 'warn', icon: IconAlertTriangle },
  busy: { tone: 'neutral', icon: IconClock },
  'to-send': { tone: 'neutral', icon: IconClock },
  off: { tone: 'neutral', icon: IconPlayerPause },
  pending: { tone: 'neutral', icon: IconClock },
  nothing: { tone: 'neutral', icon: IconCircleCheck },
  'in-step': { tone: 'ok', icon: IconCircleCheck },
}

const BAR_TONE = { ok: undefined, neutral: undefined, warn: 'warn', danger: 'danger' } as const

/** One tracker of this person's: whose account, how much of the reading it has, and when it last took something. */
function TrackerCard({
  connection,
  standing,
  uncounted,
  phone,
}: {
  connection: ScrobbleConnection
  standing: TrackerStanding | undefined
  /** The counts couldn't be loaded, so all there is to say is that it is connected. */
  uncounted: boolean
  phone: boolean
}) {
  const { t } = useLingui()
  const disconnect = useScrobbleDisconnect()
  const { connect } = useConnect(connection.service)
  const state = trackerState(connection, standing)
  const { tone, icon: StateIcon } = STATE_LOOK[state.kind]
  const { label } = connection
  const counted = state.kind !== 'off' && standing !== undefined && standing.total > 0
  const stopped = state.kind === 'signed-out' || state.kind === 'refused'
  const waiting = stopped && standing ? standing.total - standing.inStep : 0

  const words = () => {
    switch (state.kind) {
      case 'signed-out':
        return t`Signed out`
      case 'refused':
        return t`Can't sign in`
      case 'off':
        return t`Reading sync is off`
      case 'pending':
        return uncounted ? t`Connected` : null
      case 'failed':
        return plural(state.count, { one: '# not updated', other: '# not updated' })
      case 'not-found':
        return plural(state.count, { one: '# not found', other: '# not found' })
      case 'busy': {
        const time = formatTime(state.until)
        return t`Busy until ${time}`
      }
      case 'to-send':
        return plural(state.count, { one: '# to send', other: '# to send' })
      case 'nothing':
        return t`Nothing to send yet`
      case 'in-step':
        return t`In step`
    }
  }
  const text = words()

  const menu = (
    <Menu position="bottom-end" shadow="md" sheetTitle={label}>
      <Menu.Target>
        <OverflowButton size={phone ? 44 : undefined} aria-label={t`Actions for ${label}`} />
      </Menu.Target>
      <Menu.Dropdown>
        {state.kind === 'signed-out' && (
          <Menu.Item leftSection={<IconLink size={16} />} onClick={connect}>
            <Trans>Sign in again</Trans>
          </Menu.Item>
        )}
        <Menu.Item component={Link} to={TRACKER_SETTINGS} leftSection={<IconSettings size={16} />}>
          <Trans>Open tracker settings</Trans>
        </Menu.Item>
        {connection.oAuth && (
          <Menu.Item leftSection={<IconLinkOff size={16} />} onClick={() => disconnect.mutate(connection.service)}>
            <Trans>Disconnect</Trans>
          </Menu.Item>
        )}
      </Menu.Dropdown>
    </Menu>
  )
  const status =
    text === null ? (
      <Skeleton h={12} w={phone ? 64 : '40%'} aria-hidden />
    ) : (
      <span className="tracker-state-words mv-fade" data-tone={tone}>
        <StateIcon size={16} aria-hidden />
        {text}
      </span>
    )
  const count = counted && (
    <span
      className="tracker-count tnum mv-fade"
      data-tip={t`Series whose progress Maki sent and ${label} accepted. What you change on ${label} itself doesn't show here.`}
    >
      <InStep standing={standing} />
    </span>
  )
  const bar = counted && (
    <ProgressBar
      kind={tone === 'neutral' ? 'share' : 'disk'}
      tone={BAR_TONE[tone]}
      value={standing.inStep}
      max={standing.total}
      className="mv-fade"
    />
  )
  const sent =
    waiting > 0 ? (
      <Plural value={waiting} one="# series waits" other="# series wait" />
    ) : standing?.lastSentAt ? (
      <Trans>
        Last sent <TimeAgo value={standing.lastSentAt} />
      </Trans>
    ) : standing && state.kind !== 'nothing' ? (
      <Trans>Nothing sent yet</Trans>
    ) : null

  if (phone) {
    return (
      <TrackerLine connection={connection} state={status} menu={menu}>
        {(connection.username || count) && (
          <div className="tracker-line-facts">
            <span className="tracker-account">{connection.username}</span>
            {count}
          </div>
        )}
        {bar}
        {sent && <div>{sent}</div>}
      </TrackerLine>
    )
  }

  return (
    <Panel p="md" className="tracker-card" role="listitem" aria-label={label}>
      <div className="tracker-head">
        <TrackerHead connection={connection} />
        {menu}
      </div>
      <div className="tracker-state">
        {status}
        {count}
      </div>
      {bar || <span className="tracker-no-bar" />}
      <div className="tracker-foot">{sent && <span className="mv-fade">{sent}</span>}</div>
    </Panel>
  )
}

function InStep({ standing }: { standing: TrackerStanding }) {
  const inStep = formatNumber(standing.inStep)
  const total = formatNumber(standing.total)
  return (
    <Trans>
      {inStep} of {total}
    </Trans>
  )
}

/** Where reading comes from, not where it goes: it has no count of its own to be in step with. */
function KavitaCard({
  connection,
  series,
  phone,
}: {
  connection: ScrobbleConnection
  series: number | null | undefined
  phone: boolean
}) {
  const { t } = useLingui()
  const isAdmin = useAuth().can('Admin')
  const { connected, label } = connection
  const menu = isAdmin && (
    <Menu position="bottom-end" shadow="md" sheetTitle={label}>
      <Menu.Target>
        <OverflowButton size={phone ? 44 : undefined} aria-label={t`Actions for ${label}`} />
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Item component={Link} to={KAVITA_SETTINGS} leftSection={<IconSettings size={16} />}>
          <Trans>Open Kavita settings</Trans>
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
  const status = (
    <span className="tracker-state-words" data-tone={connected ? 'ok' : 'danger'}>
      {connected ? <IconCircleCheck size={16} aria-hidden /> : <IconAlertOctagon size={16} aria-hidden />}
      {connected ? <Trans>Connected</Trans> : <Trans>Can't reach it</Trans>}
    </span>
  )
  const reads =
    series == null ? (
      series === null && <Trans>What is read there isn't counted as yours.</Trans>
    ) : (
      <Plural
        value={series}
        one="# series you read there goes to your trackers"
        other="# series you read there go to your trackers"
      />
    )

  if (phone) {
    return (
      <TrackerLine connection={connection} state={status} menu={menu}>
        {connection.username && <span className="tracker-account">{connection.username}</span>}
        {reads && <div>{reads}</div>}
      </TrackerLine>
    )
  }
  return (
    <Panel p="md" className="tracker-card" role="listitem" aria-label={label}>
      <div className="tracker-head">
        <TrackerHead connection={connection} />
        {menu}
      </div>
      <div className="tracker-state">{status}</div>
      <div className="tracker-foot">{reads}</div>
    </Panel>
  )
}

/** How a tracker that isn't connected gets there: its own site, or the settings that hold its details. */
function ConnectButton({ connection, large }: { connection: ScrobbleConnection; large?: boolean }) {
  const { t } = useLingui()
  const { connect, connecting } = useConnect(connection.service)
  const isAdmin = useAuth().can('Admin')
  const { service, label, configured, oAuth, savedDetails } = connection
  const look = {
    size: large ? 'sm' : 'xs',
    variant: 'default',
    leftSection: <IconPlus size={16} />,
    'aria-label': t`Connect ${label}`,
  } as const
  if (oAuth && configured) {
    return (
      <Button {...look} loading={connecting} onClick={connect}>
        <Trans>Connect</Trans>
      </Button>
    )
  }
  if (isAdmin || (!oAuth && savedDetails != null)) {
    return (
      <Button {...look} component={Link} to={service === 'kavita' ? KAVITA_SETTINGS : TRACKER_SETTINGS}>
        <Trans>Connect</Trans>
      </Button>
    )
  }
  return (
    <span className="tracker-admin-only">
      <Trans>An admin has to set it up</Trans>
    </span>
  )
}

/** The rest of what Maki works with, on one line. */
function AlsoWorksWith({ connections }: { connections: ScrobbleConnection[] }) {
  const { t } = useLingui()
  return (
    <div className="tracker-others" role="list" aria-label={t`Also works with`}>
      <span className="tracker-others-lead" aria-hidden>
        <Trans>Also works with</Trans>
      </span>
      {connections.map((c) => (
        <div key={c.service} role="listitem" className="tracker-other">
          <TrackerIcon service={c.service} size={18} />
          <span className="tracker-name">{c.label}</span>
          <ConnectButton connection={c} />
        </div>
      ))}
    </div>
  )
}

/** The page before the first tracker: what there is to connect, instead of empty lists. */
function NoTrackers({ connections }: { connections: ScrobbleConnection[] }) {
  return (
    <section className="tracker-start">
      <h2 className="empty-state-title">
        <Trans>Connect a tracker and Maki sends it what you read</Trans>
      </h2>
      <div className="tracker-start-list" role="list">
        {connections.map((c) => (
          <Panel key={c.service} p="md" role="listitem" className="tracker-start-item">
            <span className="tracker-tile">
              <TrackerIcon service={c.service} size={24} />
            </span>
            <span className="tracker-name">{c.label}</span>
            <ConnectButton connection={c} large />
          </Panel>
        ))}
      </div>
    </section>
  )
}

/** As tall as the bars with the two lines under them. */
const SyncsSkeleton = () => (
  <div className="syncs-panel" aria-hidden>
    <Skeleton h={56} />
    <div className="syncs-range">{'\u00a0'}</div>
    <Text size="sm">{'\u00a0'}</Text>
  </div>
)

/** When the next sync is, what the last ones sent, and the log behind a button. */
function SyncsPanel({ status, query }: { status: ScrobbleStatus | undefined; query: ReturnType<typeof useScrobbleStanding> }) {
  const { t } = useLingui()
  const standing = query.data
  const [log, setLog] = useState(false)
  const syncs = standing?.syncs ?? []
  const most = Math.max(1, ...syncs.map((sync) => sync.series))
  const updates = syncs.reduce((sum, sync) => sum + sync.series, 0)
  const ran = plural(syncs.length, { one: '# sync', other: '# syncs' })
  const sent = plural(updates, { one: '# update', other: '# updates' })
  const summary = t`${ran} sent ${sent}.`
  const interval = status?.intervalMinutes ?? 30
  return (
    <Stack gap="sm">
      <SectionHeader icon={IconRefresh} title={t`Syncs`} />
      <Panel p="md" className="syncs-panel">
        <div className="syncs-head">
          <span className="syncs-next">
            {!status ? (
              <Skeleton h={14} w={140} aria-hidden />
            ) : status.running ? (
              <Trans>Syncing now</Trans>
            ) : status.nextSyncAt ? (
              <NextSync at={status.nextSyncAt} />
            ) : (
              <Trans>Not synced yet</Trans>
            )}
          </span>
          <span className="syncs-every">
            <Plural value={interval} one="Every minute" other="Every # minutes" />
          </span>
        </div>
        <SkeletonSwap loading={!standing && !query.isError} skeleton={<SyncsSkeleton />}>
          {!standing ? (
            <ListError
              title={t`Couldn't load what was sent`}
              error={query.error}
              onRetry={query.refetch}
              retrying={query.isFetching}
            />
          ) : syncs.length === 0 ? (
            <Text size="sm" c="var(--ink-3)">
              <Trans>No syncs yet.</Trans>
            </Text>
          ) : (
            <div className="syncs-panel">
              <div className="syncs-bars" role="img" aria-label={summary}>
                {syncs.map((sync) => {
                  const when = formatDateTime(sync.at)
                  const count = plural(sync.series, { one: '# series sent', other: '# series sent' })
                  return (
                    <span
                      key={sync.at}
                      className="syncs-bar"
                      data-tip={sync.series === 0 ? t`${when}: nothing new` : t`${when}: ${count}`}
                    >
                      <span
                        data-none={sync.series === 0 || undefined}
                        style={sync.series === 0 ? undefined : { height: `${Math.max(12, (sync.series / most) * 100)}%` }}
                      />
                    </span>
                  )
                })}
              </div>
              <div className="syncs-range">
                <TimeAgo value={syncs[0].at} />
                <TimeAgo value={syncs[syncs.length - 1].at} />
              </div>
              <Text size="sm" c="var(--ink-3)">
                {summary} {syncs.some((sync) => sync.series === 0) && <Trans>The low marks had nothing new.</Trans>}
              </Text>
            </div>
          )}
        </SkeletonSwap>
        <Button variant="default" size="xs" fullWidth leftSection={<IconListDetails size={16} />} onClick={() => setLog(true)}>
          <Trans>Open the log</Trans>
        </Button>
      </Panel>
      <Modal opened={log} onClose={() => setLog(false)} size={MODAL_SIZE.wide} title={<ModalHeading title={t`Sync log`} />}>
        <ActivityLog data={status} />
      </Modal>
    </Stack>
  )
}

/**
 * The scrobble log in a box of its own height. While more lines sit below the fold its foot fades, so
 * a line cut at the edge reads as more to scroll to rather than as clipped text.
 */
function ActivityLog({ data }: { data: ScrobbleStatus | undefined }) {
  const { t } = useLingui()
  const viewport = useRef<HTMLDivElement>(null)
  const [more, setMore] = useState(false)
  const measure = useCallback(() => {
    const v = viewport.current
    if (v) setMore(v.scrollHeight - v.clientHeight - v.scrollTop > 1)
  }, [])
  useLayoutEffect(measure, [measure, data?.log.length])
  // A rotation or a wider font reflows the lines without a scroll, so size changes measure too.
  useEffect(() => {
    const v = viewport.current
    if (!v || typeof ResizeObserver === 'undefined') return
    const ro = new ResizeObserver(measure)
    ro.observe(v)
    if (v.firstElementChild) ro.observe(v.firstElementChild)
    return () => ro.disconnect()
  }, [measure])

  return (
    <ScrollArea.Autosize
      mah="60vh"
      viewportRef={viewport}
      onScrollPositionChange={measure}
      className="scrobble-log-scroll"
      data-fade-end={more || undefined}
    >
      {!data ? (
        <Box p="sm">
          <Skeleton h={48} aria-hidden />
        </Box>
      ) : data.log.length > 0 ? (
        <ul className="scrobble-log">
          {dedupeKeys(data.log.map((l) => `${l.timestamp}-${l.service}-${l.message}`)).map((key, i) => {
            const l = data.log[i]
            return (
              <li key={key} className="scrobble-log-line" data-level={l.level}>
                <TimeAgo value={l.timestamp} className="scrobble-log-time" />
                <span className="scrobble-log-service">
                  {l.service && <TrackerMarks services={[l.service]} connections={data.connections} />}
                </span>
                <span className="scrobble-log-text">
                  {l.level === 'error' ? (
                    <IconAlertOctagon size={13} color="var(--danger)" className="scrobble-log-level" aria-label={t`Error`} />
                  ) : l.level === 'warning' ? (
                    <IconAlertTriangle size={13} color="var(--warn)" className="scrobble-log-level" aria-label={t`Warning`} />
                  ) : null}
                  {l.title && <span className="scrobble-log-title">{l.title}</span>}
                  {l.message}
                </span>
              </li>
            )
          })}
        </ul>
      ) : (
        <EmptyState compact mood="asleep" title={t`No activity yet.`} />
      )}
    </ScrollArea.Autosize>
  )
}

function UnmatchedCard({ item }: { item: ScrobbleUnmatchedItem }) {
  const { t } = useLingui()
  const match = useScrobbleMatch()
  const ignore = useScrobbleIgnore()
  const { data } = useScrobbleStatus()
  const [input, setInput] = useState('')

  const assign = (remoteId: string) => {
    if (!remoteId.trim()) return
    match.mutate(
      { kavitaSeriesId: item.kavitaSeriesId, service: item.service, remoteId: remoteId.trim() },
      {
        onSuccess: (data) => {
          notifications.show({ message: data.message, color: 'var(--ok)' })
          setInput('')
        },
      },
    )
  }

  return (
    <Panel p="md">
      <SeriesLine
        size="lg"
        seriesId={item.seriesId}
        title={
          <>
            <StatusDot tone="warn" aria-hidden style={{ marginInlineEnd: 8 }} />
            {item.title}
          </>
        }
        // No library series matched this title, so there is no cover to show and no empty box either.
        coverUrl={item.seriesId != null ? item.coverUrl : undefined}
        beside={<TagChip size="sm">{serviceLabel(data?.connections, item.service)}</TagChip>}
        meta={[item.reason]}
        metaLines="all"
      >
        {item.candidates.length > 0 && (
          <Stack gap={4} mt="xs">
            {item.candidates.map((c) => (
              <Group key={c.id} gap="xs">
                <Button size="compact-xs" variant="light" onClick={() => assign(c.id)}>
                  <Trans>Use</Trans>
                </Button>
                <Text size="sm" component="a" href={c.url} target="_blank" rel="noopener" c="var(--brand-fg)">
                  {c.title}
                </Text>
              </Group>
            ))}
          </Stack>
        )}
        <Group mt="sm" gap="xs">
          <TextInput
            aria-label={t`Paste series URL or id…`}
            size="xs"
            style={{ flex: '1 1 12rem' }}
            placeholder={t`Paste series URL or id…`}
            value={input}
            onChange={(e) => setInput(e.currentTarget.value)}
            onKeyDown={(e) => e.key === 'Enter' && assign(input)}
          />
          <Button size="compact-sm" onClick={() => assign(input)} loading={match.isPending} disabled={!input.trim()}>
            <Trans>Assign</Trans>
          </Button>
          <Button
            size="compact-sm"
            variant="default"
            loading={ignore.isPending}
            onClick={() => ignore.mutate({ kavitaSeriesId: item.kavitaSeriesId, service: item.service })}
          >
            <Trans>Ignore</Trans>
          </Button>
        </Group>
      </SeriesLine>
    </Panel>
  )
}

export default function ScrobblePage() {
  const { t, i18n } = useLingui()
  const { data, error, isRefetching, refetch } = useScrobbleStatus()
  const syncNow = useScrobbleSyncNow()
  const [searchParams, setSearchParams] = useSearchParams()
  const { can } = useAuth()
  const isAdmin = can('Admin')

  // Surface the OAuth redirect result once, then clean the URL.
  useEffect(() => {
    const service = searchParams.get('connected')
    const oauthError = searchParams.get('error')
    const connected = service === null ? undefined : scrobbleOAuthTrackerName(service)
    if (connected) {
      notifications.show({ message: now`${connected} connected`, color: 'var(--ok)' })
    }
    if (oauthError !== null) {
      notifications.show({ message: i18n._(scrobbleOAuthErrorLabel(oauthError)), color: 'var(--danger)', autoClose: 10000 })
    }
    if (service !== null || oauthError !== null) {
      setSearchParams({}, { replace: true })
    }
  }, [searchParams, setSearchParams, i18n])

  const canSync = useRemembered(
    'scrobble-connected',
    data?.connections.some((c) => c.service !== 'kavita' && c.connected),
  )
  const standingQuery = useScrobbleStanding(data?.lastSyncAt)
  const standing = standingQuery.data
  const trackers = data?.connections.filter((c) => c.service !== 'kavita' && isOwnTracker(c)) ?? []
  // Kavita comes last: it is where reading comes from, and the rest is where it goes.
  const cards = [...trackers, ...(data?.connections.filter((c) => c.service === 'kavita' && isOwnTracker(c)) ?? [])]
  const others = (data?.connections.filter((c) => !isOwnTracker(c)) ?? []).sort(
    (a, b) => Number(a.service === 'kavita') - Number(b.service === 'kavita'),
  )
  const otherCount = data && String(others.length)
  useEffect(() => {
    if (otherCount !== undefined) writeStored('scrobble-others', otherCount)
  }, [otherCount])
  const phone = usePhoneWidth()
  const standingOf = (service: string) => standing?.trackers.find((s) => s.service === service)

  const header = (
    <PageHeader
      compact
      title={t`Scrobble`}
      description={<Trans>Progress on a tracker is never lowered.</Trans>}
      items={[
        ...(canSync
          ? [
              {
                id: 'sync',
                label: t`Sync now`,
                icon: IconRefresh,
                primary: true,
                phone: 'button' as const,
                loading: syncNow.isPending || data?.running,
                disabled: !data,
                onClick: () =>
                  syncNow.mutate(undefined, {
                    onSuccess: (r) => notifications.show({ message: r.message }),
                  }),
              },
            ]
          : []),
        ...(isAdmin
          ? [{ id: 'trackers', label: t`Set up trackers`, icon: IconSettings, to: TRACKER_SETTINGS, wide: 'icon' as const }]
          : []),
      ]}
    />
  )

  if (error && !data) {
    return (
      <SurfaceFrame pageStyle="operational">
        {header}
        <ListError title={t`Couldn't load scrobbling`} error={error} onRetry={refetch} retrying={isRefetching} />
      </SurfaceFrame>
    )
  }

  return (
    <SurfaceFrame pageStyle="operational">
      {header}

      {error && (
        <Callout tone="danger" role="alert" mb="md">
          {errorText(error)}
        </Callout>
      )}

      {/* What is stuck comes first on a phone, where the trackers would push it off the first screen. */}
      {phone && <NeedsYouGroup area="scrobble" firstAtOnce={!data} />}

      <SkeletonSwap loading={!data} skeleton={<TrackersSkeleton phone={phone} />}>
        {trackers.length === 0 && <NoTrackers connections={others} />}
        {cards.length > 0 && (
          <TrackerList phone={phone}>
            {cards.map((c) =>
              c.service === 'kavita' ? (
                <KavitaCard key={c.service} connection={c} series={standing?.kavitaSeries} phone={phone} />
              ) : (
                <TrackerCard
                  key={c.service}
                  connection={c}
                  standing={standingOf(c.service)}
                  uncounted={standingQuery.isError}
                  phone={phone}
                />
              ),
            )}
          </TrackerList>
        )}
        {trackers.length > 0 && others.length > 0 && <AlsoWorksWith connections={others} />}
      </SkeletonSwap>

      <div className="tracker-sections">
        {!phone && <NeedsYouGroup area="scrobble" firstAtOnce={!data} />}

        {data && data.unmatched.length > 0 && (
          <Stack gap="sm" mb="xl" className="mv-fade">
            <SectionHeader icon={IconUserQuestion} title={t`Needs review`} count={data.unmatched.length} />
            <Stack gap="sm">
              {data.unmatched.map((u) => (
                <UnmatchedCard key={`${u.kavitaSeriesId}-${u.service}`} item={u} />
              ))}
            </Stack>
          </Stack>
        )}

        {(!data || trackers.length > 0 || data.recent.length > 0) && (
          <WorkColumns side={<SyncsPanel status={data} query={standingQuery} />}>
            <LatelySent data={data} trackers={trackers} />
          </WorkColumns>
        )}
      </div>
    </SurfaceFrame>
  )
}

function TrackerList({ phone, children }: { phone: boolean; children: ReactNode }) {
  const { t } = useLingui()
  const list = { role: 'list', 'aria-label': t`Connections`, children }
  return phone ? <Panel p={0} {...list} /> : <div className="tracker-cards" {...list} />
}

function TrackersSkeleton({ phone }: { phone: boolean }) {
  const count = 4
  // As many as the last time: on a phone each has a line of its own.
  const others = Number(readStored('scrobble-others', ['0', '1', '2', '3', '4', '5', '6'], '2'))
  return (
    <div aria-hidden>
      {phone ? (
        <Skeleton h={count * 49} radius="lg" />
      ) : (
        <div className="tracker-cards">
          {Array.from({ length: count }, (_, i) => (
            <Skeleton key={i} h={154} radius="lg" />
          ))}
        </div>
      )}
      {/* As tall as the line with its buttons (AlsoWorksWith). */}
      {others > 0 && (
        <div className="tracker-others">
          <span className="tracker-others-lead">{'\u00a0'}</span>
          {Array.from({ length: others }, (_, i) => (
            <div key={i} className="tracker-other">
              <Skeleton w={phone ? '100%' : 180}>
                <Button size="xs" tabIndex={-1} />
              </Skeleton>
            </div>
          ))}
        </div>
      )}
    </div>
  )
}

function LatelySent({ data, trackers }: { data: ScrobbleStatus | undefined; trackers: ScrobbleConnection[] }) {
  const { t } = useLingui()
  return (
    <Stack gap="sm">
      <SectionHeader icon={IconHistory} title={t`Lately sent`} />
      <SkeletonSwap loading={!data} skeleton={<TableSkeleton columns={3} rows={8} rowHeight={55} />}>
        {data && data.recent.length > 0 ? (
          <Panel p={0} className="table-panel scrobble-recent-panel">
            <Table.ScrollContainer minWidth={600}>
              <Table className="panel-table scrobble-recent-table" highlightOnHover>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>
                      <Trans>Series</Trans>
                    </Table.Th>
                    <Table.Th>
                      {/* The rows' own two columns, so Trackers stands over the trackers. */}
                      <div className="scrobble-result-cell">
                        <div className="scrobble-result">
                          <span>
                            <Trans>Sent</Trans>
                          </span>
                          <span className="scrobble-result-head-who">
                            <Trans>Trackers</Trans>
                          </span>
                        </div>
                      </div>
                    </Table.Th>
                    <Table.Th data-priority="low">
                      <Trans>When</Trans>
                    </Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {groupBySeries(data.recent, data.connections).map((group) => (
                    <Table.Tr key={group.key}>
                      <Table.Td>
                        <SeriesLine seriesId={group.seriesId} title={group.title || '#'} coverUrl={group.coverUrl} />
                      </Table.Td>
                      <Table.Td>
                        <div className="scrobble-result-cell">
                          <SentResult group={group} trackers={trackers} connections={data.connections} />
                          <Text size="xs" c="var(--ink-3)" className="scrobble-recent-when">
                            <TimeAgo value={group.at} />
                          </Text>
                        </div>
                      </Table.Td>
                      <Table.Td data-priority="low">
                        <Text size="sm" c="var(--ink-3)">
                          <TimeAgo value={group.at} />
                        </Text>
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          </Panel>
        ) : (
          <EmptyState compact framed mood="asleep" title={t`Nothing sent yet`} />
        )}
      </SkeletonSwap>
    </Stack>
  )
}
