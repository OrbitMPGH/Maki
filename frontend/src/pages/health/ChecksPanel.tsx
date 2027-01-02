import { Anchor, Button, Collapse, Group, Skeleton, Stack, Switch, Text } from '@mantine/core'
import { useEffect, useRef, useState, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { Menu } from '../../components/ui/Menu'
import {
  IconAlertOctagon,
  IconAlertTriangle,
  IconBooks,
  IconCheck,
  IconChevronDown,
  IconClockPlay,
  IconCloudOff,
  IconDatabase,
  IconDownload,
  IconEye,
  IconEyeOff,
  IconPlugConnected,
  IconRefresh,
  IconServer,
  IconStethoscope,
  type Icon,
} from '../../lib/icons'
import { useHealthData, type HealthAreaId, type HealthCheck, type HideFor, type SourceFailures } from '../../api/health'
import type { NeedsYouEntry } from '../../api/needsYou'
import { MetaList } from '../../components/ui/MetaList'
import { Modal } from '../../components/ui/Modal'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { ModalHeading } from '../../components/ui/ModalShell'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { linkLabel } from '../../components/needsYou/links'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { EmptyState } from '../../components/ui/EmptyState'
import { Panel } from '../../components/ui/Panel'
import { SignalStatus } from '../discover/SignalStatus'
import { useLabel } from '../../i18n-context'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { areaOf } from '../../lib/healthAreas'
import { isIssue, splitChecks } from '../../lib/healthHide'
import { AREAS } from './areaWords'
import { STATUS_LABEL, tone } from './shared'
import { Status } from './parts'
import { hiddenLabel, HIDE_LABEL, type Hide } from './useHide'

/** HealthMonitor's category strings. Anything unknown falls back to the generic system icon. */
const CATEGORY_LABEL: Record<string, MessageDescriptor> = {
  library: msg`Library`,
  storage: msg`Storage`,
  connections: msg`Connections`,
  system: msg`System`,
  downloads: msg`Downloads`,
  job: msg`Scheduled jobs`,
}

const CATEGORY_ICON: Record<string, Icon> = {
  library: IconBooks,
  storage: IconDatabase,
  connections: IconPlugConnected,
  system: IconServer,
  downloads: IconDownload,
  job: IconClockPlay,
}

/** Hide at the end of a row. The first choice is the ordinary one, so it has the tick. */
export function HideMenu({ onHide }: { onHide: (how: HideFor) => void }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  return (
    <Menu position="bottom-end" withinPortal sheetTitle={t`Hide this problem`}>
      <Menu.Target>
        <Button
          size="xs"
          variant="subtle"
          color="var(--ink-3)"
          className="health-hide"
          leftSection={<IconEyeOff size={16} />}
          aria-label={t`Hide this problem`}
        >
          <Trans>Hide</Trans>
        </Button>
      </Menu.Target>
      <Menu.Dropdown>
        {(Object.keys(HIDE_LABEL) as HideFor[]).map((how) => (
          <Menu.Item
            key={how}
            leftSection={<IconCheck size={16} style={how === 'worse' ? undefined : { visibility: 'hidden' }} />}
            onClick={() => onHide(how)}
          >
            {renderLabel(HIDE_LABEL[how])}
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  )
}

type Run = (path: string, body?: object) => void

/** Rows in the order given, each run of one repeating type folded into one. */
function CheckRows({ list, run, hide }: { list: HealthCheck[]; run: Run; hide: Hide }) {
  return collapseByType(list).map((item) =>
    Array.isArray(item) ? (
      <CheckGroup key={checkType(item[0].id)} checks={item} run={run} hide={hide} />
    ) : (
      <CheckRow key={item.id} check={item} run={run} hide={hide} />
    ),
  )
}

const worstFirst = (checks: HealthCheck[]) =>
  [...checks].sort((a, b) => Number(tone(b.status) === 'danger') - Number(tone(a.status) === 'danger'))

/** The button that opens every check, at the end of whichever heading the main column has. */
export function AllChecksButton({ onClick }: { onClick: () => void }) {
  return (
    <Button size="compact-sm" variant="subtle" color="var(--ink-3)" data-all-checks onClick={onClick}>
      <Trans>All checks</Trans>
    </Button>
  )
}

/**
 * What the main column has besides the Needs you group: the open checks the group leaves out, which nobody can
 * settle from here, and without a group the heading with the way to all checks.
 */
export function OpenChecks({
  checks,
  needs,
  loading,
  allChecks,
  run,
  hide,
}: {
  checks: HealthCheck[]
  needs: NeedsYouEntry[]
  loading: boolean
  allChecks: ReactNode
  run: Run
  hide: Hide
}) {
  const { t } = useLingui()
  const box = useRef<HTMLDivElement>(null)
  // A hidden row leaves the column. Its menu gives the focus back to a button that has just gone.
  const left = useRef(false)
  useEffect(() => {
    if (!left.current || document.activeElement !== document.body) return
    left.current = false
    const next = box.current?.querySelector<HTMLElement>('.health-hide') ?? document.querySelector<HTMLElement>('[data-all-checks]')
    next?.focus({ preventScroll: true })
  }, [checks])
  const { open, hidden } = splitChecks(checks, needs)
  const grouped = needs.length > 0
  if (grouped && (loading || open.length === 0)) return null

  return (
    <Stack gap="sm" ref={box}>
      <SectionHeader
        icon={IconStethoscope}
        title={open.length === 0 ? t`System checks` : grouped ? t`Other open checks` : t`Open checks`}
        count={open.length > 0 ? open.length : undefined}
        action={grouped || loading ? undefined : allChecks}
      />
      <Panel p="lg">
        {loading ? (
          <ChecksSkeleton />
        ) : open.length > 0 ? (
          <div className="health-group">
            <CheckRows
              list={worstFirst(open)}
              run={run}
              hide={(ids, how) => {
                left.current = true
                hide(ids, how)
              }}
            />
          </div>
        ) : checks.length === 0 ? (
          <EmptyState compact mood="asleep" title={t`No checks yet`} />
        ) : (
          <EmptyState compact mood="pleased" title={hidden.length > 0 ? t`Every other check is passing` : t`Everything is passing`} />
        )}
      </Panel>
    </Stack>
  )
}

function ChecksSkeleton() {
  return (
    <Stack gap="md" aria-hidden>
      <Skeleton h={8} w={96} />
      {[0, 1, 2].map((i) => (
        <Group key={i} gap="lg" wrap="nowrap" align="flex-start">
          <Skeleton h={10} w={64} />
          <Stack gap={8} style={{ flex: 1 }}>
            <Skeleton h={10} w={`${78 - i * 14}%`} />
            <Skeleton h={8} w="36%" />
          </Stack>
        </Group>
      ))}
    </Stack>
  )
}

/** Every check of the server, or of one area, in a window. */
export function ChecksWindow({
  opened,
  onClose,
  area,
  checks,
  run,
  hide,
}: {
  opened: boolean
  onClose: () => void
  /** Null for all of them. */
  area: HealthAreaId | null
  checks: HealthCheck[]
  run: Run
  hide: Hide
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.wide}
      title={<ModalHeading title={area ? renderLabel(AREAS[area].label) : t`All checks`} />}
    >
      <CheckList checks={area ? checks.filter((check) => areaOf(check) === area) : checks} run={run} hide={hide} />
    </Modal>
  )
}

/**
 * Problems first, then what is hidden, then the passing ones by the area they came from. Hidden problems
 * stay in the list, since the decision was "stop telling me", not "this is fine".
 */
function CheckList({ checks, run, hide }: { checks: HealthCheck[]; run: Run; hide: Hide }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [showPassing, setShowPassing] = useState(true)
  const panel = useRef<HTMLDivElement>(null)
  // A row that is hidden or shown again moves to another part of the list and takes the focus along.
  const moved = useRef<string | null>(null)
  useEffect(() => {
    const id = moved.current
    const at = document.activeElement
    // The window catches a focus that has lost its row, so that counts as lost too.
    if (!id || (at !== document.body && !at?.matches('[role="dialog"]'))) return
    moved.current = null
    panel.current
      ?.querySelector<HTMLElement>(`[data-check="${CSS.escape(id)}"] .health-hide`)
      ?.focus({ preventScroll: true })
  }, [checks])
  const change = (ids: string[], how: HideFor | null) => {
    moved.current = ids[0]
    hide(ids, how)
  }
  const { open, hidden, passing } = splitChecks(checks, [])
  const shownPassing = showPassing ? passing : []
  const categories = Array.from(new Set(shownPassing.map((c) => c.category)))
  const everyOpen = open.map((c) => c.id)

  if (checks.length === 0) return <EmptyState compact mood="asleep" title={t`No checks yet`} />
  return (
    <div ref={panel}>
      <Group gap="md" justify="flex-end" className="health-checks-action">
        <Switch
          size="xs"
          label={t`Show passing`}
          checked={showPassing}
          onChange={(e) => setShowPassing(e.currentTarget.checked)}
        />
        {everyOpen.length > 1 && (
          <Menu position="bottom-end" withinPortal sheetTitle={t`System checks`}>
            <Menu.Target>
              <OverflowButton aria-label={t`More actions for the checks`} />
            </Menu.Target>
            <Menu.Dropdown>
              <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => hide(everyOpen, 'worse')}>
                <Trans>Hide all until they get worse</Trans>
              </Menu.Item>
            </Menu.Dropdown>
          </Menu>
        )}
      </Group>
      {open.length === 0 && hidden.length === 0 && !showPassing && (
        <EmptyState compact mood="pleased" title={t`Everything is passing`} />
      )}
      {open.length > 0 && (
        <div className="health-group">
          <CheckRows list={worstFirst(open)} run={run} hide={change} />
        </div>
      )}
      {hidden.length > 0 && (
        <div className="health-group">
          <CheckHeading icon={IconEyeOff} title={t`Hidden`} count={hidden.length} />
          <CheckRows list={hidden} run={run} hide={change} />
        </div>
      )}
      {categories.map((category) => {
        const list = shownPassing.filter((c) => c.category === category)
        return (
          <div className="health-group" key={category}>
            <CheckHeading
              icon={CATEGORY_ICON[category] ?? IconServer}
              title={CATEGORY_LABEL[category] ? renderLabel(CATEGORY_LABEL[category]) : category}
              count={list.length}
            />
            <CheckRows list={list} run={run} hide={change} />
          </div>
        )
      })}
    </div>
  )
}

function CheckHeading({ icon: HeadingIcon, title, count }: { icon: Icon; title: string; count: number }) {
  return (
    <Group gap={7} className="health-group-label" wrap="nowrap">
      <HeadingIcon size={16} />
      <span>{title}</span>
      <Text span size="xs" c="var(--ink-4)" fw={400}>
        {count}
      </Text>
    </Group>
  )
}

/**
 * Checks that repeat once per series or per source. Past `COLLAPSE_AT` live issues of one type they
 * fold into a single row: eleven "monitored but has no enabled sources" rows read as eleven
 * problems and took eleven clicks to hide. The prefix is the check type; the rest of the id
 * is the series, mapping or source it is about.
 */
const COLLAPSIBLE = ['legacy:series:', 'legacy:mapping:', 'legacy:source:', 'suwayomi:missing:'] as const

const COLLAPSE_AT = 3

function checkType(id: string): string | null {
  return COLLAPSIBLE.find((prefix) => id.startsWith(prefix)) ?? null
}

/** The rows in order, with each collapsible type's live issues gathered where its first one stood. */
function collapseByType(rows: HealthCheck[]): (HealthCheck | HealthCheck[])[] {
  const issues = new Map<string, HealthCheck[]>()
  for (const row of rows) {
    const type = checkType(row.id)
    if (type && isIssue(row)) issues.set(type, [...(issues.get(type) ?? []), row])
  }
  const out: (HealthCheck | HealthCheck[])[] = []
  for (const row of rows) {
    const type = checkType(row.id)
    const group = type && isIssue(row) ? issues.get(type) : undefined
    if (!group || group.length < COLLAPSE_AT) out.push(row)
    else if (group[0] === row) out.push(group)
  }
  return out
}

const SIGNAL_ICON: Record<string, Icon> = { danger: IconAlertOctagon, warn: IconAlertTriangle }

/** A failing or warning check as an icon and a coloured word, so status never rests on colour alone. */
function CheckSignal({ status }: { status: string }) {
  const renderLabel = useLabel()
  const checkTone = tone(status)
  const SignalIcon = status === 'unavailable' ? IconCloudOff : (SIGNAL_ICON[checkTone] ?? IconAlertTriangle)
  return (
    <SignalStatus
      icon={SignalIcon}
      label={renderLabel(STATUS_LABEL[status] ?? status)}
      color={`var(--${checkTone})`}
    />
  )
}

/** The far end of a check's row: hide it, or show it again. */
function HideOrShow({ ids, hidden, hide }: { ids: string[]; hidden: boolean; hide: Hide }) {
  if (!hidden) return <HideMenu onHide={(how) => hide(ids, how)} />
  return (
    <Button size="xs" variant="default" className="health-hide" leftSection={<IconEye size={16} />} onClick={() => hide(ids, null)}>
      <Trans>Show again</Trans>
    </Button>
  )
}

function CheckGroup({
  checks,
  run,
  hide,
}: {
  checks: HealthCheck[]
  run: Run
  hide: Hide
}) {
  const [open, setOpen] = useState(false)
  const count = checks.length
  const type = checkType(checks[0].id)
  // The list never mixes hidden checks with open ones.
  const hidden = checks[0].acknowledged
  const lengths = new Set(checks.map((c) => hiddenLabel(c.hiddenFor ?? 'worse', c.hiddenUntil)))
  const worst = checks.find((c) => tone(c.status) === 'danger') ?? checks[0]
  const latest = checks.reduce((a, b) => (a.checkedAt > b.checkedAt ? a : b)).checkedAt
  const headline =
    type === 'legacy:series:' ? (
      <Plural
        value={count}
        one="# monitored series has no enabled sources"
        other="# monitored series have no enabled sources"
      />
    ) : type === 'legacy:mapping:' ? (
      <Plural
        value={count}
        one="# series is failing to refresh from its source"
        other="# series are failing to refresh from their sources"
      />
    ) : type === 'legacy:source:' ? (
      <Plural value={count} one="# source looks unstable" other="# sources look unstable" />
    ) : (
      <Plural value={count} one="# source is no longer installed in Suwayomi" other="# sources are no longer installed in Suwayomi" />
    )
  const sources = type === SOURCE_CHECK ? checks.map((c) => c.id.slice(SOURCE_CHECK.length)) : []

  return (
    <div className="health-check-group">
      <div className="health-check" data-check={checks[0].id} data-hidden={hidden || undefined}>
        <div style={{ minWidth: 0 }}>
          <Text size="sm" c={hidden ? 'var(--ink-3)' : 'var(--ink-hi)'} fw={hidden ? undefined : 600}>
            {headline}
          </Text>
          <Text component="div" size="xs" c="var(--ink-3)" mt={2}>
            <MetaList items={[<TimeAgo key="latest" value={latest} />, hidden && lengths.size === 1 && [...lengths][0]]} />
          </Text>
          <Button
            size="compact-xs"
            variant="subtle"
            mt={4}
            px={0}
            aria-expanded={open}
            rightSection={<IconChevronDown size={12} className="health-disclosure-chevron" data-open={open || undefined} />}
            onClick={() => setOpen((o) => !o)}
          >
            {open ? <Trans>Hide the list</Trans> : <Plural value={count} one="Show # check" other="Show all # checks" />}
          </Button>
        </div>
        {hidden ? <Status value={worst.status} /> : <CheckSignal status={worst.status} />}
        <div className="health-check-actions">
          {sources.length > 0 && (
            <Button
              size="xs"
              variant="default"
              leftSection={<IconRefresh size={16} />}
              onClick={() => run('/sources/refresh', { names: sources })}
            >
              <Trans>Refresh all</Trans>
            </Button>
          )}
          <HideOrShow ids={checks.map((c) => c.id)} hidden={hidden} hide={hide} />
        </div>
      </div>
      <Collapse expanded={open} keepMounted={false} className="health-check-group-collapse">
        <div className="health-check-group-body">
          {checks.map((check) => (
            <CheckRow key={check.id} check={check} run={run} hide={hide} groupStatus={worst.status} />
          ))}
        </div>
      </Collapse>
    </div>
  )
}

/** Id prefix of HealthCheckService's grouped warning for a source failing on several series at once. */
const SOURCE_CHECK = 'legacy:source:'

function CheckRow({
  check,
  run,
  hide,
  groupStatus,
}: {
  check: HealthCheck
  run: Run
  hide: Hide
  /** Set on a grouped type's own rows: the status the group already shows, which a row only repeats when it differs. */
  groupStatus?: string
}) {
  const renderLabel = useLabel()
  const issue = isIssue(check)
  const source = check.id.startsWith(SOURCE_CHECK) && issue ? check.id.slice(SOURCE_CHECK.length) : null
  const failures = useSourceFailures(source)
  const count = failures?.series.length ?? 0
  const refreshing = failures?.refreshing ?? false
  const hidden = check.acknowledged
  const loud = issue && !hidden
  const category = CATEGORY_LABEL[check.category] ? renderLabel(CATEGORY_LABEL[check.category]) : check.category

  return (
    <div
      className="health-check"
      data-check={check.id}
      data-hidden={hidden || undefined}
      data-own-status={(groupStatus !== undefined && check.status !== groupStatus) || undefined}
    >
      <div style={{ minWidth: 0 }}>
        <Text
          size="sm"
          c={hidden ? 'var(--ink-3)' : loud ? 'var(--ink-hi)' : 'var(--ink-2)'}
          fw={loud && groupStatus === undefined ? 600 : undefined}
        >
          {check.message}
        </Text>
        <Text component="div" size="xs" c="var(--ink-3)" mt={2}>
          <MetaList
            items={[
              issue && groupStatus === undefined && category,
              <TimeAgo key="checked" value={check.checkedAt} />,
              hidden && hiddenLabel(check.hiddenFor ?? 'worse', check.hiddenUntil),
            ]}
          />
        </Text>
      </div>
      {(groupStatus === undefined || check.status !== groupStatus) &&
        (loud ? <CheckSignal status={check.status} /> : <Status value={check.status} />)}
      <div className="health-check-actions">
        {source !== null && (
          <Button
            size="xs"
            variant="default"
            leftSection={<IconRefresh size={16} />}
            className="tnum"
            loading={refreshing}
            disabled={count === 0}
            onClick={() => run(`/sources/${encodeURIComponent(source)}/refresh`)}
          >
            {refreshing ? <RefreshProgress failures={failures!} /> : <Trans>Refresh</Trans>}
          </Button>
        )}
        {check.url && (
          <Button component={Link} to={check.url} size="xs" variant="default">
            {renderLabel(linkLabel(check.url))}
          </Button>
        )}
        {(issue || hidden) && <HideOrShow ids={[check.id]} hidden={hidden} hide={hide} />}
      </div>
      {source !== null && <AffectedSeries source={source} />}
    </div>
  )
}

/** The series a source fails on. Asked again while it refreshes, and now and then for a refresh begun elsewhere. */
function useSourceFailures(source: string | null): SourceFailures | undefined {
  return useHealthData<SourceFailures>(`/sources/${encodeURIComponent(source ?? '')}`, source !== null, (data) =>
    data?.refreshing ? 3000 : 10_000,
  ).data
}

/** How far a refresh is. The hidden copy holds the widest count, so the polls do not widen it as it runs. */
function RefreshProgress({ failures: { done, total, series } }: { failures: SourceFailures }) {
  const widest = Math.max(total, series.length)
  return (
    <span className="pending-reserve">
      <span>{total > 0 ? refreshingLabel(done, total) : <Trans>Refreshing</Trans>}</span>
      <span aria-hidden>{refreshingLabel(widest, widest)}</span>
    </span>
  )
}

/** Which series a source fails on. `progress` for a row whose own button doesn't say how far a refresh is. */
export function AffectedSeries({ source, progress }: { source: string; progress?: boolean }) {
  const [open, setOpen] = useState(false)
  const failures = useSourceFailures(source)
  const count = failures?.series.length ?? 0
  if (!failures || count === 0) return null
  return (
    <div className="health-affected">
      <Group gap="md">
        <Button
          size="compact-xs"
          variant="subtle"
          px={0}
          aria-expanded={open}
          rightSection={<IconChevronDown size={12} className="health-disclosure-chevron" data-open={open || undefined} />}
          onClick={() => setOpen((o) => !o)}
        >
          {open ? (
            <Trans>Hide affected series</Trans>
          ) : (
            <Plural value={count} one="Show # affected series" other="Show # affected series" />
          )}
        </Button>
        {progress && failures.refreshing && (
          <Text span size="xs" c="var(--info)" className="tnum">
            <RefreshProgress failures={failures} />
          </Text>
        )}
      </Group>
      <Collapse expanded={open} keepMounted={false}>
        <div className="health-source-series">
          {failures.series.map((m) => (
            <div key={m.id}>
              <Anchor component={Link} to={`/series/${m.seriesId}`} className="series-title" underline="hover">
                {m.title}
              </Anchor>
              <Text size="xs" c="var(--ink-4)" lineClamp={2}>
                {m.error}
              </Text>
            </div>
          ))}
        </div>
      </Collapse>
    </div>
  )
}

function refreshingLabel(done: number, total: number) {
  return (
    <Trans>
      Refreshing {done} of {total}
    </Trans>
  )
}
