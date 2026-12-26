import { Menu } from '../components/ui/Menu'
import { Modal } from '../components/ui/Modal'
import '../styles/health.css'
import { FilterChip, ListToolbar } from '../components/ui/ListToolbar'
import { FilterMenuButton } from '../components/ListControls'
import { useTabSwitched } from '../lib/useTabSwitch'
import { ActionIcon, Anchor, Badge, Box, Button, Checkbox, Collapse, Divider, Group, Image, Pagination, Popover, Select, SimpleGrid, Skeleton, Stack, Switch, Table, Tabs, Text, VisuallyHidden } from '@mantine/core'
import {
  IconActivity,
  IconAlertOctagon,
  IconAlertTriangle,
  IconBooks,
  IconCheck,
  IconCircleCheck,
  IconChevronDown,
  IconCloudOff,
  IconClock,
  IconClockPlay,
  IconCloudDownload,
  IconCopy,
  IconDatabase,
  IconDownload,
  IconEye,
  IconEyeOff,
  IconFileImport,
  IconFileOff,
  IconFileZip,
  IconFolder,
  IconLink,
  IconLinkOff,
  IconListCheck,
  IconLock,
  IconPencil,
  IconPlugConnected,
  IconPhotoScan,
  IconPlayerPause,
  IconPlayerPlay,
  IconPlayerStop,
  IconRefresh,
  IconRowRemove,
  IconScan,
  IconServer,
  IconSettings,
  IconStethoscope,
  IconTrash,
  type Icon,
} from '../lib/icons'
import { Fragment, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useDebouncedValue } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { Link, useLocation, useSearchParams } from 'react-router-dom'
import { useImageCache, usePauseQueue, useRebuildImageCache, useResumeQueue } from '../api/hooks'
import { usePausePageConversion } from '../api/pageConversion'
import { chapterRangeLabel } from '../api/requests'
import { notifications } from '../lib/toast'
import {
  emptyFilesVerdict,
  useHealthAction,
  useHealthData,
  useHideChecks,
  type Analysis,
  type FileDetail,
  type FileRef,
  type HealthCheck,
  type HealthFile,
  type HealthFilesPage,
  type HealthOperation,
  type HealthOverview,
  type RunningItem,
  type RunningWork,
  type ScheduledJob,
  type MatchCounterpart,
  type MissingSummary,
  type MoveEvidence,
  type OperationDetail,
  type OperationGroup as OperationGroupData,
  type SourceFailures,
  type UnlinkedCase,
  type UnlinkedMatch,
  type UnlinkedSummary,
  type HideFor,
} from '../api/health'
import { useNeedsYou, type NeedsYouEntry } from '../api/needsYou'
import { MetaList } from '../components/ui/MetaList'
import { OverflowButton } from '../components/ui/OverflowButton'
import { PageBar, PageBarSearch } from '../components/ui/PageBar'
import { HeaderActionButton, PageHeader, type HeaderAction } from '../components/ui/PageHeader'
import { linkLabel } from '../components/needsYou/links'
import { NeedsYouGroup } from '../components/needsYou/NeedsYouGroup'
import { SectionHeader } from '../components/ui/SectionHeader'
import { EmptyState } from '../components/ui/EmptyState'
import { Panel } from '../components/ui/Panel'
import { PanelTitle } from '../components/ui/PanelTitle'
import { ModalFooter, ModalHeading } from '../components/ui/ModalShell'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { Callout } from '../components/ui/Callout'
import { Note } from '../components/ui/Note'
import { TableSkeleton } from '../components/ui/TableSkeleton'
import { ListError } from '../components/ui/ListState'
import { FigureStrip } from '../components/ui/FigureStrip'
import { IconBrandMark } from '../components/IconBrandMark'
import { StatusDot } from '../components/ui/StatusDot'
import { SignalStatus } from './discover/SignalStatus'
import { MonoValue } from '../components/ui/MonoValue'
import { SeriesLine } from '../components/ui/SeriesLine'
import { formatBytes, formatDateTime, formatNumber, formatPercent, formatTime, formatWeekdayDate } from '../format'
import { useLabel } from '../i18n-context'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural, t } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { relativeTime } from '../components/ui/time'
import { TimeAgo } from '../components/ui/TimeAgo'
import { MODAL_SIZE } from '../components/ui/modalSizes'
import { Tooltip } from '../components/ui/Tooltip'
import { readStored, writeStored } from '../components/ui/viewPrefs'
import { goToOnPage } from '../lib/pageScroll'
import { usePhoneWidth } from '../lib/phoneWidth'
import { forget, willLeave, willReturn } from '../lib/reflow'
import { checkIdsOf, hideStateOf, isIssue, isOpenIssue, splitChecks } from '../lib/healthHide'
import { addPicks, deleteCalls, planDelete, runDeletes, withoutPicks, type DeletePlan, type HealthPick } from '../lib/healthPicks'
import { SelectionBar, type SelectionAction } from '../components/ui/SelectionBar'
import { ProgressBar } from '../components/ui/ProgressBar'

const NO_NEEDS: NeedsYouEntry[] = []

/** Select value standing for "no pinned source": let the series' priority order decide. */
const AUTOMATIC = 'automatic'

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

const tone = (status: string) =>
  status === 'error' || status === 'failed' || status === 'corrupt'
    ? 'danger'
    : ['warning', 'partial', 'open', 'review'].includes(status)
      ? 'warn'
      : ['healthy', 'complete', 'completed', 'resolved', 'ok'].includes(status)
        ? 'ok'
        : ['running', 'applying', 'deleting', 'downloading', 'info'].includes(status)
          ? 'info'
          : 'neutral'

const color = (status: string) => `var(--${tone(status)})`

/** The wire values HealthMonitor and the scan/operation services send. Anything else shows as sent. */
const STATUS_LABEL: Record<string, MessageDescriptor> = {
  healthy: msg`Healthy`,
  ok: msg`OK`,
  warning: msg`Warning`,
  error: msg`Error`,
  failed: msg`Failed`,
  corrupt: msg`Corrupt`,
  partial: msg`Partial`,
  open: msg`Open`,
  review: msg`Needs review`,
  resolved: msg`Resolved`,
  ignored: msg`Ignored`,
  acknowledged: msg`Acknowledged`,
  pending: msg`Pending`,
  running: msg`Running`,
  applying: msg`Applying`,
  deleting: msg`Deleting`,
  downloading: msg`Downloading`,
  complete: msg`Complete`,
  completed: msg`Completed`,
  cancelled: msg`Cancelled`,
  unavailable: msg`Unavailable`,
  disabled: msg`Disabled`,
}

const bytes = (size: number, missing: string) => (size < 0 ? missing : formatBytes(size))

/** Rows per page of every paged list, as HealthController returns them. */
const PAGE_SIZE = 30

/** Moves a pager back to its last page once that page empties, so a dismissed last row never strands it. */
function useClampedPage(page: number, setPage: (page: number) => void, total: number | undefined) {
  useEffect(() => {
    if (total === undefined) return
    const last = Math.max(1, Math.ceil(total / PAGE_SIZE))
    if (page > last) setPage(last)
  }, [page, setPage, total])
}

/** A pager for one of the paged lists, shown above one page or while away from the first. */
function ListPager({ page, onChange, total }: { page: number; onChange: (page: number) => void; total: number | undefined }) {
  if (total === undefined || (total <= PAGE_SIZE && page <= 1)) return null
  return <Pagination value={page} onChange={onChange} total={Math.max(page, Math.ceil(total / PAGE_SIZE))} />
}

const RUNNING_STATES = ['pending', 'running', 'applying', 'deleting', 'downloading']

/** Operation states with nothing left to do, which the Repairs list lets you dismiss. */
const FINISHED_STATES = ['completed', 'cancelled', 'failed']

/** HealthScanService's finding kinds, in the order the filter lists them. */
const FINDING_LABEL: Record<string, MessageDescriptor> = {
  missing: msg`Missing`,
  empty: msg`Empty`,
  corrupt: msg`Corrupt`,
  noPages: msg`No pages`,
  damagedImage: msg`Damaged image`,
  duplicate: msg`Duplicate`,
  unlinked: msg`Not linked`,
  sizeMismatch: msg`Size mismatch`,
  ambiguousNames: msg`Ambiguous names`,
  unreadable: msg`Unreadable`,
}

/** The good news for a finding kind with nothing open, once the library has been scanned. */
const NO_FINDING: Record<string, MessageDescriptor> = {
  missing: msg`No missing files`,
  empty: msg`No empty files`,
  corrupt: msg`No corrupt files`,
  noPages: msg`No files without pages`,
  damagedImage: msg`No damaged images`,
  duplicate: msg`No duplicate files`,
  unlinked: msg`Every file is linked`,
  sizeMismatch: msg`No size mismatches`,
  unreadable: msg`No unreadable files`,
}

const FINDING_STATES = ['open', 'acknowledged', 'ignored', 'resolved']

/** The Files tab's state filter as the address holds it: `all`, or one state. Open when it names none. */
const stateFromAddress = (value: string | null) =>
  value === 'all' ? null : value && FINDING_STATES.includes(value) ? value : 'open'

/** What one copy of a set of identical archives is for. */
const COPY_ROLE: Record<'keep' | 'spare' | 'missing', MessageDescriptor> = {
  keep: msg`Keep`,
  spare: msg`Spare`,
  missing: msg`Missing`,
}

const copyRole = (c: { kept: boolean; missing: boolean }) => (c.kept ? 'keep' : c.missing ? 'missing' : 'spare')

/** HealthMatchService.Cases, in the order the Unlinked summary lists them: one-click first. */
const CASE_ORDER: UnlinkedCase[] = ['import', 'rival', 'noChapter', 'outside', 'unrecognized', 'identical', 'moved']

const CASE_LABEL: Record<UnlinkedCase, MessageDescriptor> = {
  import: msg`Ready to import`,
  rival: msg`Chapter already has a file`,
  noChapter: msg`Chapter not in the series yet`,
  outside: msg`Not in a series folder`,
  unrecognized: msg`Name not recognised`,
  identical: msg`Identical to another file`,
  moved: msg`New path of a missing file`,
}

const CASE_HINT: Record<UnlinkedCase, MessageDescriptor> = {
  import: msg`Nothing holds these chapters yet, so importing just links them. Nothing to compare.`,
  rival: msg`Another file already backs the chapter. Open each one to compare the two before keeping either.`,
  noChapter: msg`The series has no chapter with this number. Refresh the series, then import.`,
  outside: msg`No series owns the folder these sit in. Bring the folder in from the Import page.`,
  unrecognized: msg`The file name has no chapter or volume number. Rename it to the library's format and rescan.`,
  identical: msg`Byte for byte the same as another file. The Duplicate filter deletes the spare copy.`,
  moved: msg`A missing file's record most likely belongs to this file. The Missing filter relinks it.`,
}

/** "Ch. 77–85" from whatever chapters a file backs, or null when none carries a number. */
function chapterSpan(chapters: { number?: number }[]) {
  const numbers = chapters.map((c) => c.number).filter((n): n is number => n != null)
  return numbers.length === 0 ? null : chapterRangeLabel(Math.min(...numbers), Math.max(...numbers))
}

/** What a history entry records, as HealthScanService/HealthOperationService/HealthMonitor tag it. */
const HISTORY_KIND_LABEL: Record<string, MessageDescriptor> = {
  scan: msg`Scan`,
  repair: msg`Repair`,
  delete: msg`Delete`,
  job: msg`Job`,
  transition: msg`Status change`,
  review: msg`Review`,
  import: msg`Import`,
  relink: msg`Relink`,
  record: msg`Record`,
}

const HISTORY_KIND_ICON: Record<string, Icon> = {
  scan: IconScan,
  repair: IconRefresh,
  delete: IconTrash,
  job: IconClockPlay,
  transition: IconStethoscope,
  review: IconEye,
  import: IconFileImport,
  relink: IconLink,
  record: IconRefresh,
}

/** Keyed by tone, so every status that reads as fixed, a warning or broken shares a shape. */
const TRANSITION_ICON: Record<string, Icon> = {
  ok: IconCircleCheck,
  warn: IconAlertTriangle,
  danger: IconAlertOctagon,
}

const TODAY = msg`Today`
const YESTERDAY = msg`Yesterday`

interface HistoryEntry {
  id: number
  createdAt: string
  kind: string
  message: string
  status?: string | null
  /** The status a status change left. Unknown for a check's first change. */
  from?: string | null
}

function Status({ value, hint }: { value: string; hint?: boolean }) {
  const renderLabel = useLabel()
  return (
    <StatusDot tone={hint ? 'info' : tone(value)} live={value === 'running'}>
      {renderLabel(STATUS_LABEL[value] ?? value)}
    </StatusDot>
  )
}

/** The files of offline folders, held in one note: nobody can say they are gone, and every fix is refused. */
function OnHoldNote({ count, paths, action }: { count: number; paths: string[]; action?: ReactNode }) {
  const path = paths[0] ?? ''
  const list = paths.join(', ')
  return (
    <Callout
      tone="warn"
      mb="md"
      title={<Plural value={count} one="# file is on hold" other="# files are on hold" />}
      actions={action}
    >
      {paths.length > 1 ? (
        <Trans>
          These folders are offline, so Maki can't tell what is really gone: {list}. It looks again when they are back.
        </Trans>
      ) : (
        <Trans>{path} is offline, so Maki can't tell what is really gone. It looks again when the folder is back.</Trans>
      )}
    </Callout>
  )
}

const NOTE_KINDS = ['none', 'scan', 'hold'] as const

/**
 * The line under the tabs: what the last scan skipped, or on Files the files an offline folder holds.
 * It arrives with the overview, after the page is drawn, so a visit that follows one with a note keeps
 * the note's room free until then.
 */
function HealthNotes({ overview, files }: { overview: HealthOverview | undefined; files: boolean }) {
  const refresh = useHealthAction()
  const key = files ? 'health-note-files' : 'health-note'
  const held = files ? (overview?.roots.filter((r) => r.offline && r.onHold > 0) ?? []) : []
  const text = overview?.scanNotes.join(' ')
  const stored = overview?.scanNoteStored
  const kind = held.length > 0 ? 'hold' : text || stored ? 'scan' : 'none'
  const shown = overview ? kind : readStored(key, NOTE_KINDS, 'none')
  useEffect(() => {
    if (overview) writeStored(key, kind)
  }, [overview, key, kind])

  if (shown === 'none') return null
  const button = (
    <Button
      size="xs"
      variant="default"
      leftSection={<IconRefresh size={16} />}
      loading={refresh.isPending}
      onClick={() => refresh.mutate({ path: '/refresh', body: {} })}
    >
      <Trans>Check again</Trans>
    </Button>
  )
  const note =
    shown === 'hold' ? (
      <OnHoldNote count={held.reduce((sum, r) => sum + r.onHold, 0)} paths={held.map((r) => r.path)} action={button} />
    ) : (
      <Note tone="warn" mb>
        {text || (stored ? <Trans>Last partial scan: {stored}</Trans> : '\u00a0')}
      </Note>
    )
  if (overview) return note
  return (
    <div aria-hidden inert style={{ visibility: 'hidden' }}>
      {note}
    </div>
  )
}

/** What the Files tab lists, beside the state that is in the address. */
interface ListedFiles {
  search: string
  root: string | null
  kind: string | null
  fileCase: UnlinkedCase | null
  page: number
}

export default function HealthPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'overview'
  // Quick while a scan is in flight so its progress moves; otherwise only a slow check for scans
  // that started elsewhere.
  const overview = useHealthData<HealthOverview>('', true, (data) =>
    data?.scans.some((s) => RUNNING_STATES.includes(s.status)) ? 5000 : 30_000,
  )
  const scanning = overview.data?.scans.some((s) => RUNNING_STATES.includes(s.status)) ?? false
  const [fileId, setFileId] = useState<number | null>(null)
  const [operationId, setOperationId] = useState<number | null>(null)
  const [search, setSearch] = useState('')
  const [root, setRoot] = useState<string | null>(null)
  const [kind, setKind] = useState<string | null>(null)
  // Under the Unlinked filter, one case of it.
  const [fileCase, setFileCase] = useState<UnlinkedCase | null>(null)
  const state = stateFromAddress(params.get('state'))
  const [page, setPage] = useState(1)
  // Kept through every filter, search and page. A pick holds what its row said when it was made, since
  // the row may be out of sight by the time something acts on it.
  const [selected, setSelected] = useState<Map<number, HealthPick>>(new Map())
  // The address can change the state filter without a click here (Back), which lists other files.
  const [listedState, setListedState] = useState(state)
  if (listedState !== state) {
    setListedState(state)
    setPage(1)
  }
  // The rest of the filters are not in the address, so Back takes them from what the entry showed last.
  const { key: entryKey } = useLocation()
  const [entryLists] = useState(() => new Map<string, ListedFiles>())
  const [shownEntry, setShownEntry] = useState(entryKey)
  if (shownEntry !== entryKey) {
    setShownEntry(entryKey)
    const left = entryLists.get(entryKey)
    if (left) {
      setSearch(left.search)
      setRoot(left.root)
      setKind(left.kind)
      setFileCase(left.fileCase)
      setPage(left.page)
    }
  }
  useEffect(() => {
    entryLists.set(entryKey, { search, root, kind, fileCase, page })
  }, [entryLists, entryKey, search, root, kind, fileCase, page])
  // What the bulk delete dialog will remove.
  const [deleteTargets, setDeleteTargets] = useState<DeletePlan | null>(null)
  const [deleting, setDeleting] = useState(false)
  // What a bulk action could not do, kept on screen until dismissed.
  const [report, setReport] = useState<{ summary: string; failures: DeleteReport['failures'] } | null>(null)
  const [historyPage, setHistoryPage] = useState(1)
  const [repairPage, setRepairPage] = useState(1)

  const [debouncedSearch] = useDebouncedValue(search, 300)
  const query = new URLSearchParams({ page: String(page), search: debouncedSearch })
  if (root) query.set('rootId', root)
  if (kind) query.set('kind', kind)
  if (state) query.set('state', state)
  if (kind === 'unlinked' && fileCase) query.set('case', fileCase)

  // The server answers the Duplicate filter with one row per set of identical copies.
  const grouped = kind === 'duplicate'
  const files = useHealthData<HealthFilesPage>(
    `/files?${query}`,
    tab === 'files',
    scanning ? 5000 : false,
    true,
  )
  // Keep placeholder rows on screen while a new filter loads, but block selection and bulk actions
  // until the response for the active filter arrives.
  const filesStale = files.isPlaceholderData || search !== debouncedSearch
  const currentFiles = filesStale ? undefined : files.data
  const filesTotal = files.data?.total
  const operations = useHealthData<{ items: OperationGroupData[]; total: number }>(
    `/operations?page=${repairPage}`,
    tab === 'repairs',
    (data) => (data?.items.some((g) => RUNNING_STATES.includes(g.status)) ? 5000 : false),
    true,
  )
  const history = useHealthData<{ items: HistoryEntry[]; total: number }>(
    `/history?page=${historyPage}`,
    tab === 'history',
    false,
    true,
  )
  useClampedPage(page, setPage, currentFiles?.total)
  useClampedPage(repairPage, setRepairPage, operations.data?.total)
  useClampedPage(historyPage, setHistoryPage, history.data?.total)

  // Separate instances so one control's pending state does not spin the others.
  const action = useHealthAction()
  const refresh = useHealthAction()
  const quick = useHealthAction()
  const run = (path: string, body = {}) => quick.mutate({ path, body })
  const scanRoot = tab === 'files' && root ? Number(root) : null
  const scanRootPath = scanRoot ? overview.data?.roots.find((r) => r.id === scanRoot)?.path : undefined
  const refilter = (apply: () => void) => {
    apply()
    setPage(1)
  }
  const pickKind = (value: string | null) =>
    refilter(() => {
      setKind(value)
      setFileCase(null)
    })
  const setAddress = (changes: Record<string, string>, replace = false) =>
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev)
        for (const [key, value] of Object.entries(changes)) next.set(key, value)
        return next
      },
      { replace },
    )
  // What the group on top draws, so the checks under it are the ones it leaves out. It can hold back a new one.
  const needsYou = useNeedsYou('health', tab === 'overview')
  const [drawn, setDrawn] = useState<NeedsYouEntry[] | undefined>(needsYou.data)
  const needs = drawn ?? NO_NEEDS
  const hide = useHide(overview.data?.checks ?? [])
  // A figure at the top leads to a place on this page, which may first have to open its tab.
  const checksRef = useRef<HTMLDivElement>(null)
  const filesRef = useRef<HTMLDivElement>(null)
  const goingTo = useRef<string | null>(null)
  const goToTab = (next: 'overview' | 'files') => {
    const target = next === 'files' ? filesRef : checksRef
    if (tab === next && target.current) goToOnPage(target.current)
    else goingTo.current = next
  }
  useEffect(() => {
    const target = tab === 'files' ? filesRef : checksRef
    if (goingTo.current === tab && target.current) goToOnPage(target.current)
    goingTo.current = null
  }, [tab])
  const showChecks = () => {
    goToTab('overview')
    if (tab !== 'overview') setAddress({ tab: 'overview' })
  }
  const showOpenFiles = () => {
    goToTab('files')
    refilter(() => {
      setSearch('')
      setRoot(null)
      setKind(null)
      setFileCase(null)
    })
    setAddress({ tab: 'files', state: 'open' }, tab === 'files')
  }
  const bulk = (path: string, body: { fileIds: number[]; [option: string]: unknown }) =>
    action.mutate({ path, body }, { onSuccess: () => setSelected((now) => withoutPicks(now, body.fileIds)) })
  const keepPicked = (keep: ReadonlySet<number>) =>
    setSelected((now) => new Map([...now].filter(([id]) => keep.has(id))))
  // A bulk action that reports what it could not do: a toast when everything went, the list otherwise.
  // `sent` is given when it acts on the selection: those go, except what was refused.
  const bulkWithReport = (path: string, body: object, summarize: (result: BulkResult) => string, sent: number[] = []) =>
    action.mutate(
      { path, body },
      {
        onSuccess: (raw) => {
          const result = raw as unknown as BulkResult
          const refused = new Set((result.failures ?? []).map((failure) => failure.id))
          setSelected((now) => withoutPicks(now, sent.filter((id) => !refused.has(id))))
          const summary = summarize(result)
          if (result.failures?.length) setReport({ summary, failures: result.failures })
          else {
            setReport(null)
            notifications.show({ color: 'var(--ok)', message: summary })
          }
        },
      },
    )
  // The bulk buttons share one mutation; only the one that started it shows pending.
  const bulkKey = (v: typeof action.variables) => {
    if (!v) return null
    const body = v.body as { verify?: boolean; state?: string }
    if (v.path === '/scans') return body.verify ? 'verify' : 'rescan'
    if (v.path === '/findings/review') return body.state ?? null
    return v.path
  }
  const bulkPending = (key: string) => action.isPending && bulkKey(action.variables) === key
  const ids = [...selected.keys()]
  // A grouped row stands for every copy in it, so selecting it selects them all.
  const rowEntries = (file: HealthFile): [number, HealthPick][] =>
    (grouped && file.copies ? file.copies : [file]).map((copy) => [
      copy.id,
      {
        version: copy.version,
        relativePath: copy.relativePath,
        spare: 'spare' in copy && copy.spare,
        fromDuplicates: grouped,
        kinds: copy.findings.map((f) => f.kind),
        reviewed: copy.findings.some((f) => f.state === 'acknowledged' || f.state === 'ignored'),
      },
    ])
  const toggle = (entries: [number, HealthPick][], on: boolean) => {
    if (filesStale) return
    if (on) setSelected((now) => addPicks(now, entries))
    else {
      const off = new Set(entries.map(([id]) => id))
      setSelected((now) => new Map([...now].filter(([id]) => !off.has(id))))
    }
  }
  const pageEntries = files.data?.items.flatMap(rowEntries) ?? []
  const pageIds = pageEntries.map(([id]) => id)
  const pageCount = pageIds.length
  const pagePicked = pageCount > 0 && pageIds.every((id) => selected.has(id))
  const pickedOnPage = pageIds.filter((id) => selected.has(id)).length
  const deletePlan = planDelete(selected)
  const deletableCount = deletePlan.files.length + deletePlan.spares.length
  const spares = grouped ? files.data?.spares : undefined
  const sparesTotal = spares?.total ?? 0
  const sparesShown = spares?.items.length ?? 0
  const pickedWith = (kinds: string[]) =>
    [...selected].filter(([, pick]) => pick.kinds.some((k) => kinds.includes(k)))
  const damaged = pickedWith(DAMAGE)
  // The server takes no more than 100 replacements in one call.
  const damagedNow = damaged.slice(0, 100)
  const damagedCount = damaged.length
  const damagedMax = damagedNow.length
  const resized = pickedWith(['sizeMismatch'])
  const resizedCount = resized.length
  const unlinkedIds = pickedWith(['unlinked']).map(([id]) => id)
  const unlinkedCount = unlinkedIds.length
  const reviewedIds = [...selected].filter(([, pick]) => pick.reviewed).map(([id]) => id)
  const reviewedCount = reviewedIds.length
  // The most the server takes in one call of everything but deletions and replacements.
  const tooMany = (count: number) => (count > 500 ? t`No more than 500 files at a time` : undefined)
  const moves = kind === 'missing' ? files.data?.moves : undefined
  const cases = kind === 'unlinked' ? files.data?.cases : undefined
  const queryError = overview.error ?? files.error ?? operations.error ?? history.error
  const error = queryError ?? action.error ?? quick.error ?? refresh.error
  // Hidden checks are still issues, but they are issues someone has already decided about, so they
  // do not belong in a number whose job is to say "something needs you".
  const openChecks = overview.data?.checks.filter(isOpenIssue) ?? []
  const issues = openChecks.length
  const warnings = openChecks.filter((c) => c.status === 'warning').length
  const errors = issues - warnings
  // Red is kept for something broken; a page of warnings reads as a page of failures otherwise.
  const issuesTone = errors > 0 ? 'danger' : issues > 0 ? 'warn' : undefined
  const emptyVerdict = emptyFilesVerdict(overview.data, state, !!debouncedSearch || !!root || !!fileCase)
  const { lastFullScan, files: fileCount = 0, openFiles = 0 } = overview.data ?? {}
  const lastFullScanAt = lastFullScan?.status === 'completed' ? relativeTime(lastFullScan.finishedAt) : null
  const selectedCount = selected.size
  const tabSwitched = useTabSwitched(tab)
  const tabRow = useRef<HTMLDivElement>(null)
  const phone = usePhoneWidth()
  const scanAction: HeaderAction = {
    id: 'scan',
    label: t`Scan files`,
    icon: IconScan,
    primary: true,
    variant: 'default',
    phone: 'button',
    menuWidth: 320,
    menu: (
      <>
        {scanRootPath && (
          <Menu.Label>
            <Trans>Only {scanRootPath}, the root chosen on the Files tab</Trans>
          </Menu.Label>
        )}
        <Menu.Item onClick={() => run('/scans', { rootFolderId: scanRoot })}>
          <Text size="sm" fw={600}>
            <Trans>Index</Trans>
          </Text>
          <Text size="xs" c="var(--ink-4)">
            <Trans>Finds missing, new or broken files. Takes seconds.</Trans>
          </Text>
        </Menu.Item>
        <Menu.Item onClick={() => run('/scans', { rootFolderId: scanRoot, verify: true })}>
          <Text size="sm" fw={600}>
            <Trans>Verify</Trans>
          </Text>
          <Text size="xs" c="var(--ink-4)">
            <Trans>Reads every byte to catch rotted files. About half an hour per 100 GB.</Trans>
          </Text>
        </Menu.Item>
      </>
    ),
  }
  const checksPanel = (
    <div ref={needs.length > 0 ? undefined : checksRef} className="health-figure-target">
      <ChecksPanel
        checks={overview.data?.checks ?? []}
        needs={needs}
        loading={overview.isPending || (!drawn && needsYou.failureCount === 0)}
        run={run}
        hide={hide}
      />
    </div>
  )

  const pagePickBox = useRef<HTMLInputElement>(null)
  const clearPicks = useCallback((restoreFocus: boolean) => {
    setSelected(new Map())
    if (restoreFocus) pagePickBox.current?.focus({ preventScroll: true })
  }, [])

  const bulkActions: SelectionAction[] = [
    {
      key: 'rescan',
      label: t`Rescan`,
      icon: IconScan,
      onRun: () => bulk('/scans', { fileIds: ids, force: true }),
      loading: bulkPending('rescan'),
      reason: tooMany(selectedCount),
    },
    {
      key: 'verify',
      label: t`Verify`,
      icon: IconStethoscope,
      onRun: () => bulk('/scans', { fileIds: ids, force: true, verify: true }),
      loading: bulkPending('verify'),
      reason: tooMany(selectedCount),
    },
    {
      key: 'acknowledged',
      label: t`Acknowledge`,
      icon: IconCircleCheck,
      onRun: () => bulk('/findings/review', { fileIds: ids, state: 'acknowledged' }),
      loading: bulkPending('acknowledged'),
      reason: tooMany(selectedCount),
    },
    {
      key: 'ignored',
      label: t`Ignore`,
      icon: IconEyeOff,
      onRun: () => bulk('/findings/review', { fileIds: ids, state: 'ignored' }),
      loading: bulkPending('ignored'),
      reason: tooMany(selectedCount),
    },
  ]
  // Each only while a pick can use it, and sent for those picks alone, so its label counts them.
  const bulkMore: SelectionAction[] = [
    ...(reviewedCount > 0
      ? [
          {
            key: 'open',
            label: plural(reviewedCount, { one: 'Reopen # file', other: 'Reopen # files' }),
            icon: IconEye,
            onRun: () => bulk('/findings/review', { fileIds: reviewedIds, state: 'open' }),
            loading: bulkPending('open'),
            reason: tooMany(reviewedCount),
          },
        ]
      : []),
    ...(unlinkedCount > 0
      ? [
          {
            key: 'import',
            label: plural(unlinkedCount, { one: 'Import # unlinked file', other: 'Import # unlinked files' }),
            icon: IconFileImport,
            onRun: () => bulk('/imports', { fileIds: unlinkedIds }),
            loading: bulkPending('/imports'),
            reason: tooMany(unlinkedCount),
          },
        ]
      : []),
    ...(damagedCount > 0
      ? [
          {
            key: 'replace',
            label:
              damagedCount > damagedMax
                ? t`Get the first ${damagedMax} new copies`
                : plural(damagedCount, { one: 'Get a new copy', other: 'Get # new copies' }),
            icon: IconDownload,
            onRun: () =>
              bulkWithReport(
                '/repairs/bulk',
                { files: damagedNow.map(([fileId, { version }]) => ({ fileId, version })) },
                (r) => {
                  const requested = r.requested ?? 0
                  const verifying = r.verifying ?? 0
                  return verifying > 0
                    ? t`Requested ${requested}. ${verifying} only indexed so far are being read in full first; request those again once that finishes.`
                    : plural(requested, { one: 'Requested # replacement', other: 'Requested # replacements' })
                },
                damagedNow.map(([id]) => id),
              ),
            loading: bulkPending('/repairs/bulk'),
          },
        ]
      : []),
    ...(resizedCount > 0
      ? [
          {
            key: 'records',
            label: plural(resizedCount, { one: 'Update the record', other: 'Update # records' }),
            icon: IconRefresh,
            onRun: () =>
              bulkWithReport(
                '/records/refresh',
                { fileIds: resized.map(([id]) => id) },
                ({ updated = 0 }) => plural(updated, { one: 'Updated # record', other: 'Updated # records' }),
                resized.map(([id]) => id),
              ),
            loading: bulkPending('/records/refresh'),
            reason: tooMany(resizedCount),
          },
        ]
      : []),
  ]

  const deleteFiles = async (plan: DeletePlan) => {
    setDeleting(true)
    const { deleted, failures, remaining, error: stopped } = await runDeletes(deleteCalls(plan), async (call) => {
      const result = await action.mutateAsync({
        path: '/deletions/bulk',
        body: {
          files: call.files.map(({ id: fileId, version }) => ({ fileId, version })),
          confirmed: true,
          spares: call.spares,
        },
      })
      return result as unknown as DeleteReport
    })
    setDeleting(false)
    setDeleteTargets(null)
    keepPicked(remaining)
    const deletedCount = deleted
    const failedCount = failures.length
    const leftCount = remaining.size
    const done = plural(deleted, { one: 'Deleted # archive', other: 'Deleted # archives' })
    if (failedCount > 0) setReport({ summary: t`${deletedCount} deleted, ${failedCount} refused:`, failures })
    else setReport(null)
    // The page's own note says why a call failed. This says how far it got.
    if (stopped !== undefined && deleted > 0)
      notifications.show({
        color: 'var(--warn)',
        message: `${done}, ${plural(leftCount, { one: '# is still there', other: '# are still there' })}`,
      })
    else if (stopped === undefined && failedCount === 0 && deleted > 0) notifications.show({ color: 'var(--ok)', message: done })
  }

  return (
    <SurfaceFrame pageStyle="operational" className="health-surface" data-page-bar="wide">
      <PageBar
        title={t`Health`}
        tabs={[
          { value: 'overview', label: t`Overview` },
          { value: 'files', label: t`Files` },
          { value: 'repairs', label: t`Repairs` },
          { value: 'history', label: t`History` },
        ]}
        value={tab}
        onChange={(value) => setAddress({ tab: value })}
        watch={tabRow}
        actions={
          <>
            <PageBarSearch />
            <HeaderActionButton action={scanAction} size="xs" />
          </>
        }
      />
      <PageHeader
        compact
        title={t`Health`}
        items={[
          {
            id: 'check',
            label: t`Check now`,
            icon: IconRefresh,
            phone: 'icon',
            loading: refresh.isPending,
            onClick: () => refresh.mutate({ path: '/refresh', body: {} }),
          },
          {
            id: 'settings',
            label: t`Health settings`,
            icon: IconSettings,
            to: '/settings?tab=system&s=health',
            wide: 'icon',
          },
          scanAction,
        ]}
      />

      {error && (
        <Note
          tone="danger"
          role="alert"
          mb
          closeLabel={queryError ? undefined : t`Dismiss`}
          onClose={() => {
            action.reset()
            quick.reset()
            refresh.reset()
          }}
        >
          {error.message}
        </Note>
      )}
      <FigureStrip
        className="health-figures"
        loading={overview.isPending}
        figures={[
          {
            label: t`Server issues`,
            value: issues,
            tone: issuesTone,
            // The blank line keeps the strip's height while the checks load or none is open.
            hint:
              errors > 0 && warnings > 0 ? (
                <Trans>
                  <Plural value={errors} one="# error" other="# errors" />, <Plural value={warnings} one="# warning" other="# warnings" />
                </Trans>
              ) : errors > 0 ? (
                <Plural value={errors} one="# error" other="# errors" />
              ) : warnings > 0 ? (
                <Plural value={warnings} one="# warning" other="# warnings" />
              ) : (
                '\u00a0'
              ),
            action: t`Go to checks`,
            onPress: showChecks,
            mark: (
              <span className="brand-mark empty-state-mark">
                <IconBrandMark mood={overview.isPending ? 'awake' : issues > 0 ? 'asking' : 'pleased'} size={40} />
              </span>
            ),
          },
          {
            label: t`Open file problems`,
            value: overview.data?.openFindings ?? 0,
            tone: 'warn',
            hint:
              openFiles > 0 ? (
                <Plural value={openFiles} one="in # file" other="in # files" comment="Under the number of open file problems" />
              ) : undefined,
            action: t`Show files`,
            onPress: showOpenFiles,
          },
          { label: t`Files scanned`, value: overview.data?.files ?? 0 },
        ]}
      />

      {overview.data?.scans
        .filter((s) => ['pending', 'running'].includes(s.status))
        .map((scan) => {
          const { id: scanId, completed, total } = scan
          const scanStatus = renderLabel(STATUS_LABEL[scan.status] ?? scan.status)
          const scanTitle = scan.verify
            ? t`Verify scan ${scanId}: ${scanStatus}`
            : t`Index scan ${scanId}: ${scanStatus}`
          const indeterminate = scan.status === 'pending' || total <= 0
          return (
            <Panel key={scan.id} p="sm" mb="lg">
              <Stack gap="xs">
                <Group justify="space-between" wrap="nowrap" gap="md">
                  <Group gap="sm" wrap="wrap" style={{ minWidth: 0 }}>
                    <StatusDot tone="info" live>
                      {scanTitle}
                    </StatusDot>
                    <Text size="sm" c="var(--ink-3)" className="tnum">
                      {plural(total, {
                        one: `${completed} / # file inspected`,
                        other: `${completed} / # files inspected`,
                      })}
                    </Text>
                  </Group>
                  <Button size="xs" variant="default" onClick={() => run(`/scans/${scan.id}/cancel`)}>
                    <Trans>Cancel scan</Trans>
                  </Button>
                </Group>
                <ProgressBar
                  kind="working"
                  value={indeterminate ? null : completed}
                  max={total}
                  moving={scan.status === 'running'}
                  label={indeterminate ? scanTitle : undefined}
                />
              </Stack>
            </Panel>
          )
        })}
      <Tabs
        value={tab}
        onChange={(value) => setAddress({ tab: value ?? 'overview' })}
        variant="unstyled"
        className="tab-stage"
        data-tab-switched={tabSwitched || undefined}
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
      >
        <Tabs.List ref={tabRow}>
          <Tabs.Tab value="overview">
            <Trans>Overview</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="files">
            <Trans>Files</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="repairs">
            <Trans>Repairs</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="history">
            <Trans>History</Trans>
          </Tabs.Tab>
        </Tabs.List>
        <HealthNotes overview={overview.data} files={tab === 'files'} />

        <Tabs.Panel value="overview">
          <div ref={needs.length > 0 ? checksRef : undefined} className="health-figure-target">
            <NeedsYouGroup
              area="health"
              onEntries={setDrawn}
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
          </div>
          <Stack gap="xl">
            {/* A phone opens on what needs someone, with what is running under it. */}
            {phone && checksPanel}
            <RunningPanel compact={phone} />
            {!phone && checksPanel}
            <ScheduledPanel />
            <CachePanel />
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="files">
          <Stack ref={filesRef} className="health-figure-target">
            <ListToolbar
              label={t`Search and filter files`}
              search={{
                value: search,
                onChange: (value) => refilter(() => setSearch(value)),
                onClear: () => refilter(() => setSearch('')),
                placeholder: t`Search file paths`,
                pending: search !== debouncedSearch || (debouncedSearch !== '' && files.isPlaceholderData),
              }}
              filterCount={(kind ? 1 : 0) + (root ? 1 : 0)}
              filters={
                <>
                  <FilterMenuButton
                    icon={IconListCheck}
                    label={t`State`}
                    anyLabel={t`All states`}
                    value={state}
                    onChange={(v) => setAddress({ state: v ?? 'all' }, true)}
                    options={FINDING_STATES.map((value) => ({ value, label: renderLabel(STATUS_LABEL[value]) }))}
                  />
                  <FilterMenuButton
                    icon={IconAlertTriangle}
                    label={t`Finding`}
                    anyLabel={t`All findings`}
                    value={kind}
                    onChange={pickKind}
                    options={Object.keys(FINDING_LABEL)
                      .filter((value) => value !== 'ambiguousNames')
                      .map((value) => ({ value, label: renderLabel(FINDING_LABEL[value]) }))}
                  />
                  {(overview.data?.roots.length ?? 0) > 0 && (
                    <FilterMenuButton
                      icon={IconFolder}
                      label={t`Root folder`}
                      anyLabel={t`All roots`}
                      value={root}
                      onChange={(v) => refilter(() => setRoot(v))}
                      options={overview.data?.roots.map((r) => ({ value: String(r.id), label: r.path })) ?? []}
                    />
                  )}
                </>
              }
              count={
                filesTotal != null &&
                (grouped ? (
                  <Plural value={filesTotal} one="# set of copies" other="# sets of copies" />
                ) : (
                  <Plural value={filesTotal} one="# file" other="# files" />
                ))
              }
              shown={filesTotal}
              chips={
                (kind || root) && (
                  <>
                    {kind && <FilterChip label={renderLabel(FINDING_LABEL[kind] ?? kind)} onRemove={() => pickKind(null)} />}
                    {kind === 'unlinked' && fileCase && (
                      <FilterChip label={renderLabel(CASE_LABEL[fileCase])} onRemove={() => refilter(() => setFileCase(null))} />
                    )}
                    {root && (
                      <FilterChip
                        label={overview.data?.roots.find((r) => String(r.id) === root)?.path ?? root}
                        onRemove={() => refilter(() => setRoot(null))}
                      />
                    )}
                  </>
                )
              }
              onClear={() =>
                refilter(() => {
                  setSearch('')
                  setRoot(null)
                  setKind(null)
                  setFileCase(null)
                })
              }
            />

            {selectedCount === 0 && sparesTotal > 0 && (
              <Panel p="xs" className="health-bulk-bar">
                <Text size="sm">
                  <Plural
                    value={sparesTotal}
                    one="# spare copy is identical to a file that stays, and no chapter reads from it."
                    other="# spare copies are identical to files that stay, and no chapter reads from them."
                  />
                </Text>
                <Button
                  size="xs"
                  color="var(--danger)"
                  variant="light"
                  leftSection={<IconTrash size={16} />}
                  disabled={filesStale}
                  onClick={() => {
                    const current = currentFiles?.spares
                    if (current) setDeleteTargets({ files: [], spares: current.items, kept: 0 })
                  }}
                >
                  {sparesShown < sparesTotal ? (
                    <Trans>Delete the first {sparesShown}</Trans>
                  ) : (
                    <Plural value={sparesShown} one="Delete the spare copy" other="Delete all # spare copies" />
                  )}
                </Button>
              </Panel>
            )}

            {selectedCount === 0 && moves && (
              <MissingBar
                moves={moves}
                action={action}
                disabled={filesStale}
                onRelinkAll={() => {
                  const current = currentFiles?.moves
                  if (!current) return
                  bulkWithReport(
                    '/moves/bulk',
                    {
                      items: current.items.map((m) => ({
                        fileId: m.fileId,
                        version: m.version,
                        targetId: m.targetId,
                        targetVersion: m.targetVersion,
                      })),
                    },
                    ({ relinked = 0 }) => plural(relinked, { one: 'Relinked # file', other: 'Relinked # files' }),
                  )
                }}
                onFetch={(items) => {
                  if (filesStale) return
                  bulkWithReport(
                    '/repairs/bulk',
                    { files: items.map(({ id: fileId, version }) => ({ fileId, version })) },
                    ({ requested = 0 }) => plural(requested, { one: 'Requested # replacement', other: 'Requested # replacements' }),
                  )
                }}
                onClear={(items) => {
                  if (filesStale) return
                  setDeleteTargets({ files: items, spares: [], kept: 0 })
                }}
              />
            )}

            {cases && (
              <CasesBar
                cases={cases}
                active={fileCase}
                select={(next) => refilter(() => setFileCase(next))}
                pending={action.isPending && action.variables?.path === '/imports'}
                disabled={filesStale}
                onImportAll={() => {
                  const current = currentFiles?.cases
                  if (!current) return
                  bulkWithReport('/imports', { fileIds: current.importable.items.map((f) => f.id) }, ({ linked = 0 }) =>
                    plural(linked, { one: 'Imported # archive', other: 'Imported # archives' }),
                  )
                }}
              />
            )}

            {report && (
              <Note tone="danger" role="alert" closeLabel={t`Dismiss`} onClose={() => setReport(null)}>
                <Text size="sm" mb="xs">
                  {report.summary}
                </Text>
                {report.failures.map((failure) => (
                  <Text key={failure.id} size="xs" style={{ overflowWrap: 'anywhere' }}>
                    {failure.relativePath}: {failure.message}
                  </Text>
                ))}
              </Note>
            )}

            {files.isPending ? (
              <TableSkeleton columns={6} />
            ) : files.data?.items.length === 0 ? (
              <EmptyState
                compact
                framed
                mood={emptyVerdict === 'clean' ? 'pleased' : 'asleep'}
                title={
                  emptyVerdict !== 'clean'
                    ? t`No files match`
                    : kind && NO_FINDING[kind]
                      ? renderLabel(NO_FINDING[kind])
                      : t`No open file problems`
                }
                description={
                  emptyVerdict === 'neverScanned'
                    ? t`Run a scan to inventory the library.`
                    : emptyVerdict === 'clean' && lastFullScanAt
                      ? plural(fileCount, {
                          one: `# file was scanned ${lastFullScanAt}.`,
                          other: `All # files were scanned ${lastFullScanAt}.`,
                        })
                      : undefined
                }
              />
            ) : (
              <Panel
                p={0}
                className="table-panel filter-results"
                data-stale={files.isPlaceholderData || undefined}
                aria-busy={files.isPlaceholderData || undefined}
              >
                <Table.ScrollContainer minWidth={880}>
                  {/* Fixed, so the archive path takes what the other columns leave and loses its middle. */}
                  <Table highlightOnHover className="panel-table" layout="fixed">
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th w={40}>
                          <Checkbox
                            ref={pagePickBox}
                            aria-label={t`Select every file on this page`}
                            disabled={filesStale}
                            checked={pagePicked}
                            indeterminate={pickedOnPage > 0 && !pagePicked}
                            onChange={(e) => toggle(pageEntries, e.currentTarget.checked)}
                          />
                        </Table.Th>
                        <Table.Th>
                          <Trans>Archive</Trans>
                        </Table.Th>
                        <Table.Th w={90}>
                          <Trans>Size</Trans>
                        </Table.Th>
                        <Table.Th w={120}>
                          <Trans>Status</Trans>
                        </Table.Th>
                        <Table.Th w={200}>
                          <Trans>Findings</Trans>
                        </Table.Th>
                        <Table.Th w={100}><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {files.data?.items.map((file) => {
                        const { relativePath } = file
                        const entries = rowEntries(file)
                        const rowSelected = entries.every(([id]) => selected.has(id))
                        const others = grouped ? (file.copies ?? []).filter((c) => c.id !== file.id) : []
                        const foundAt = moves?.rows[String(file.id)]
                        // Only worth a label while the list mixes cases.
                        const fileCaseOf = !fileCase ? file.detail?.case : undefined
                        return (
                        <Table.Tr key={file.id} data-selected={rowSelected || undefined}>
                          <Table.Td>
                            <Checkbox
                              aria-label={
                                grouped ? t`Select every copy of ${relativePath}` : t`Select ${relativePath}`
                              }
                              disabled={filesStale}
                              checked={rowSelected}
                              indeterminate={!rowSelected && entries.some(([id]) => selected.has(id))}
                              onChange={(e) => toggle(entries, e.currentTarget.checked)}
                            />
                          </Table.Td>
                          <Table.Td>
                            <MonoValue value={file.relativePath} copy fz="var(--type-meta)" />
                            {grouped ? (
                              <ul className="health-copy-list">
                                {others.length === 0 && (
                                  <li>
                                    <Text size="xs" c="var(--ink-3)">
                                      <Trans>No other copy is left. Verify this file to clear the finding.</Trans>
                                    </Text>
                                  </li>
                                )}
                                {others.map((copy) => {
                                  const { relativePath: copyPath } = copy
                                  return (
                                    <li key={copy.id}>
                                      <span className="health-copy-role" data-role={copyRole(copy)}>
                                        {renderLabel(COPY_ROLE[copyRole(copy)])}
                                      </span>
                                      <Anchor
                                        component="button"
                                        type="button"
                                        size="xs"
                                        className="health-copy-link"
                                        underline="hover"
                                        disabled={filesStale}
                                        aria-label={t`Review ${copyPath}`}
                                        onClick={() => {
                                          if (!filesStale) setFileId(copy.id)
                                        }}
                                      >
                                        {copyPath}
                                      </Anchor>
                                    </li>
                                  )
                                })}
                              </ul>
                            ) : (
                              <Text size="xs" c="var(--ink-3)">
                                {file.analyzedAt ? <TimeAgo value={file.analyzedAt} /> : <Trans>Not analyzed</Trans>}
                              </Text>
                            )}
                            {foundAt && (
                              <Text size="xs" c="var(--ink-3)" className="health-row-note">
                                <span className="health-copy-role" data-role={foundAt.evidence === 'nameOnly' ? 'spare' : 'keep'}>
                                  {foundAt.evidence === 'nameOnly' ? <Trans>Possible match</Trans> : <Trans>Found</Trans>}
                                </span>
                                <span className="health-row-path">{foundAt.targetPath}</span>
                              </Text>
                            )}
                            {fileCaseOf && (
                              <Text size="xs" c="var(--ink-3)" className="health-row-note">
                                <span className="health-copy-role">{renderLabel(CASE_LABEL[fileCaseOf])}</span>
                              </Text>
                            )}
                          </Table.Td>
                          <Table.Td>{bytes(file.size, t`Missing`)}</Table.Td>
                          <Table.Td>
                            <Status value={file.status} hint={file.status === 'partial'} />
                          </Table.Td>
                          <Table.Td>
                            <Group gap="xs">
                              {file.findings.map((f) => (
                                <StatusDot key={f.id} tone={tone(f.severity)}>
                                  {renderLabel(FINDING_LABEL[f.kind] ?? f.kind)}
                                </StatusDot>
                              ))}
                            </Group>
                          </Table.Td>
                          <Table.Td>
                            <Button size="xs" variant="default" disabled={filesStale} onClick={() => setFileId(file.id)}>
                              <Trans>Review</Trans>
                            </Button>
                          </Table.Td>
                        </Table.Tr>
                        )
                      })}
                    </Table.Tbody>
                  </Table>
                </Table.ScrollContainer>
              </Panel>
            )}
            <ListPager page={page} onChange={setPage} total={files.data?.total} />
          </Stack>
          <SelectionBar
            open={tab === 'files' && selectedCount > 0}
            label={t`Selected files`}
            count={selectedCount}
            countNote={
              pickedOnPage < selectedCount
                ? plural(pickedOnPage, { one: '# on this page', other: '# on this page' })
                : undefined
            }
            all={{
              label: plural(pageCount, { one: 'All # on this page', other: 'All # on this page' }),
              pressed: pagePicked,
              onToggle: () => toggle(pageEntries, !pagePicked),
            }}
            actions={bulkActions}
            more={[bulkMore]}
            danger={[
              {
                key: 'delete',
                label:
                  deletableCount === 0
                    ? t`Delete`
                    : plural(deletableCount, { one: 'Delete # archive', other: 'Delete # archives' }),
                icon: IconTrash,
                onRun: () => setDeleteTargets(deletePlan),
                loading: deleting,
                reason: deletableCount === 0 ? t`These are the copies that stay` : undefined,
              },
            ]}
            busy={action.isPending || deleting}
            onClose={clearPicks}
          />
        </Tabs.Panel>

        <Tabs.Panel value="repairs">
          <Stack
            className="filter-results"
            data-stale={operations.isPlaceholderData || undefined}
            aria-busy={operations.isPlaceholderData || undefined}
          >
            {operations.data?.items.map((group) => (
              <OperationGroup key={group.key} group={group} onReview={setOperationId} />
            ))}
            {operations.data?.items.length === 0 && (
              <EmptyState
                compact
                framed
                mood="asleep"
                title={t`No repairs or deletions requested`}
                description={t`Repairs and deletions you start on the Files tab show here.`}
              />
            )}
            <ListPager page={repairPage} onChange={setRepairPage} total={operations.data?.total} />
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="history">
          <Stack>
            {history.isLoading && <TableSkeleton columns={2} />}
            {!!history.data?.items.length && (
              <div
                className="filter-results"
                data-stale={history.isPlaceholderData || undefined}
                aria-busy={history.isPlaceholderData || undefined}
              >
                <HistoryTimeline entries={history.data.items} />
              </div>
            )}
            {history.data?.items.length === 0 && (
              <EmptyState compact framed mood="asleep" title={t`Nothing in the history yet`} />
            )}
            <ListPager page={historyPage} onChange={setHistoryPage} total={history.data?.total} />
          </Stack>
        </Tabs.Panel>
      </Tabs>

      {fileId != null && (
        <FileReview
          key={fileId}
          id={fileId}
          close={() => setFileId(null)}
          openFile={setFileId}
          openOperation={(id) => {
            setOperationId(id)
            setFileId(null)
          }}
        />
      )}
      {operationId != null && (
        <OperationReview key={operationId} id={operationId} close={() => setOperationId(null)} open={setOperationId} />
      )}

      <BulkDeleteModal
        // A fresh dialog per batch, so a confirmation ticked for one never carries over to the next.
        key={deleteTargets ? [...deleteTargets.files, ...deleteTargets.spares].map((f) => f.id).join(',') : 'closed'}
        opened={deleteTargets != null}
        close={() => setDeleteTargets(null)}
        plan={deleteTargets ?? NOTHING_TO_DELETE}
        pending={deleting}
        onConfirm={() => {
          if (deleteTargets) void deleteFiles(deleteTargets)
        }}
      />
    </SurfaceFrame>
  )
}

/**
 * The Missing filter's two answers above the table: files found again at a new path, relinked in
 * one go, and files gone for good, grouped by folder because a deleted or renamed series folder
 * takes every file in it along. Folders of an offline root are listed without a fix.
 */
function MissingBar({
  moves,
  action,
  disabled,
  onRelinkAll,
  onFetch,
  onClear,
}: {
  moves: MissingSummary
  action: ReturnType<typeof useHealthAction>
  disabled?: boolean
  onRelinkAll: () => void
  onFetch: (items: FileRef[]) => void
  onClear: (items: FileRef[]) => void
}) {
  const { total, weak, items, gone, onHold } = moves
  const shown = items.length
  if (total === 0 && weak === 0 && gone.length === 0 && onHold.length === 0) return null
  return (
    <Panel p="sm" className="health-summary">
      {total > 0 && (
        <div className="health-summary-row">
          <div>
            <Text size="sm" fw={600}>
              <Plural value={total} one="# file found at a new path" other="# files found at a new path" />
            </Text>
            <Text size="xs" c="var(--ink-3)">
              <Trans>
                Most likely a folder renamed or reorganised outside Maki. Relinking points the records at the files
                where they are now; nothing on disk moves.
              </Trans>
            </Text>
          </div>
          <Button
            size="xs"
            leftSection={<IconLink size={16} />}
            loading={action.isPending && action.variables?.path === '/moves/bulk'}
            disabled={disabled || (action.isPending && action.variables?.path !== '/moves/bulk')}
            onClick={onRelinkAll}
          >
            {shown < total ? <Trans>Relink the first {shown}</Trans> : <Plural value={shown} one="Relink it" other="Relink all #" />}
          </Button>
        </div>
      )}
      {weak > 0 && (
        <Text size="xs" c="var(--ink-3)" className="health-summary-row">
          <Plural
            value={weak}
            one="# more matches a file by name only. Open it to compare before relinking."
            other="# more match a file by name only. Open each to compare before relinking."
          />
        </Text>
      )}
      {gone.map((group) => {
        const { folder, count } = group
        const taken = group.items.length
        const left = count - taken
        return (
          <div key={folder} className="health-summary-row">
            <div className="health-summary-label">
              <MonoValue value={folder || '/'} fz="var(--type-meta)" />
              <Text size="xs" c="var(--ink-3)">
                <Plural value={count} one="# file gone, nowhere else in the library" other="# files gone, nowhere else in the library" />
              </Text>
              {left > 0 && (
                <Text size="xs" c="var(--ink-3)">
                  <Trans>
                    {taken} at a time.{' '}
                    <Plural value={left} one="The other # stays in the list." other="The other # stay in the list." />
                  </Trans>
                </Text>
              )}
            </div>
            <Group gap="xs" wrap="nowrap">
              <Button
                size="xs"
                variant="default"
                leftSection={<IconDownload size={16} />}
                disabled={disabled || action.isPending}
                onClick={() => onFetch(group.items)}
              >
                {left > 0 ? (
                  <Trans>
                    Download {taken} of {count}
                  </Trans>
                ) : (
                  <Trans>Download again</Trans>
                )}
              </Button>
              <Button size="xs" color="var(--danger)" variant="light" disabled={disabled} onClick={() => onClear(group.items)}>
                {left > 0 ? (
                  <Trans>
                    Clear {taken} of {count}
                  </Trans>
                ) : (
                  <Trans>Clear records</Trans>
                )}
              </Button>
            </Group>
          </div>
        )
      })}
      {onHold.map(({ folder, count }) => (
        <div key={`held:${folder}`} className="health-summary-row">
          <div className="health-summary-label">
            <MonoValue value={folder || '/'} fz="var(--type-meta)" />
            <Text size="xs" c="var(--ink-3)">
              <Plural value={count} one="# file" other="# files" />
            </Text>
          </div>
          <Text size="sm" c="var(--ink-3)" className="health-on-hold">
            <IconClock size={16} aria-hidden />
            <Trans>On hold</Trans>
          </Text>
        </div>
      ))}
    </Panel>
  )
}

/**
 * The Unlinked filter sorted by what each file needs. The ones that only need importing go in one
 * click; every other case filters the table down to itself and says what to do about it.
 */
function CasesBar({
  cases,
  active,
  select,
  pending,
  disabled,
  onImportAll,
}: {
  cases: UnlinkedSummary
  active: UnlinkedCase | null
  select: (next: UnlinkedCase | null) => void
  pending: boolean
  disabled?: boolean
  onImportAll: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const count = (c: UnlinkedCase) => cases.counts.find((x) => x.case === c)?.count ?? 0
  const present = CASE_ORDER.filter((c) => count(c) > 0)
  if (present.length === 0) return null
  const importShown = cases.importable.items.length
  const importTotal = cases.importable.total

  return (
    <Panel p="sm" className="health-summary">
      {present.map((c) => {
        const n = count(c)
        const label = renderLabel(CASE_LABEL[c])
        return (
          <div key={c} className="health-summary-row" data-active={active === c || undefined}>
            <div>
              <Text size="sm" fw={600}>
                {formatNumber(n)} {label}
              </Text>
              <Text size="xs" c="var(--ink-3)">
                {renderLabel(CASE_HINT[c])}
              </Text>
              {c === 'outside' && (
                <ul className="health-copy-list">
                  {cases.outside.map((o) => {
                    const { folder, count: inFolder } = o
                    return (
                      <li key={folder}>
                        <MonoValue value={folder} fz="var(--type-meta)" />
                        <Text size="xs" c="var(--ink-4)">
                          {formatNumber(inFolder)}
                        </Text>
                      </li>
                    )
                  })}
                </ul>
              )}
            </div>
            <Group gap="xs" wrap="nowrap">
              {c === 'import' && (
                <Button size="xs" leftSection={<IconFileImport size={16} />} loading={pending} disabled={disabled} onClick={onImportAll}>
                  {importShown < importTotal ? (
                    <Trans>Import the first {importShown}</Trans>
                  ) : (
                    <Plural value={importShown} one="Import it" other="Import all #" />
                  )}
                </Button>
              )}
              {c === 'outside' && (
                <Button component={Link} to="/import" size="xs" variant="default">
                  <Trans>Import page</Trans>
                </Button>
              )}
              <Button
                size="xs"
                variant={active === c ? 'light' : 'subtle'}
                aria-pressed={active === c}
                aria-label={active === c ? t`Show all unlinked files` : t`Show only: ${label}`}
                onClick={() => select(active === c ? null : c)}
              >
                {active === c ? <Trans>Show all</Trans> : <Trans>Show</Trans>}
              </Button>
            </Group>
          </div>
        )
      })}
    </Panel>
  )
}

/** The audit trail as a timeline, one block per day, newest first as the server pages it. */
function HistoryTimeline({ entries }: { entries: HistoryEntry[] }) {
  const { i18n } = useLingui()
  const renderLabel = useLabel()
  const days = useMemo(() => {
    const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
    const today = startOfDay(new Date())
    const groups: { key: number; label: string; entries: HistoryEntry[] }[] = []
    for (const entry of entries) {
      const key = startOfDay(new Date(entry.createdAt))
      let group = groups.at(-1)
      if (group?.key !== key) {
        const ago = Math.round((today - key) / 86_400_000)
        const label = ago === 0 ? i18n._(TODAY) : ago === 1 ? i18n._(YESTERDAY) : formatWeekdayDate(entry.createdAt)
        group = { key, label, entries: [] }
        groups.push(group)
      }
      group.entries.push(entry)
    }
    return groups
  }, [entries, i18n])

  return (
    <Panel p={0} className="health-history">
      {days.map((day) => (
        <section key={day.key} className="health-history-day">
          <h3 className="health-history-date">{day.label}</h3>
          <ol className="health-history-rows">
            {day.entries.map((entry) => {
              const change = entry.kind === 'transition' && entry.status ? entry.status : null
              // A status change shows where it ended by shape as well as colour, so a fix and a
              // breakage never differ by hue alone.
              const KindIcon = change
                ? (TRANSITION_ICON[tone(change)] ?? IconStethoscope)
                : (HISTORY_KIND_ICON[entry.kind] ?? IconStethoscope)
              // A clean scan is routine; colour only what changed state or came back partial.
              const routine = !entry.status || (entry.kind === 'scan' && entry.status === 'completed')
              const entryTone = routine ? 'neutral' : tone(entry.status!)
              const previous = entry.from ? renderLabel(STATUS_LABEL[entry.from] ?? entry.from) : null
              return (
                <li key={entry.id} className="health-history-row" data-tone={entryTone}>
                  <span className="health-history-icon" aria-hidden>
                    <KindIcon size={16} />
                  </span>
                  <div className="health-history-body">
                    <Text size="sm" className="health-history-message">
                      {entry.message}
                    </Text>
                    <Text size="xs" c="var(--ink-3)" className="health-history-meta">
                      <span>{renderLabel(HISTORY_KIND_LABEL[entry.kind] ?? entry.kind)}</span>
                      {change && (
                        <>
                          <span className="health-history-status">{renderLabel(STATUS_LABEL[change] ?? change)}</span>
                          {previous && (
                            <span>
                              <Trans>from {previous}</Trans>
                            </span>
                          )}
                        </>
                      )}
                    </Text>
                  </div>
                  <time dateTime={entry.createdAt} title={formatDateTime(entry.createdAt)} className="health-history-time">
                    {formatTime(entry.createdAt)}
                  </time>
                </li>
              )
            })}
          </ol>
        </section>
      ))}
    </Panel>
  )
}

/** What the bulk endpoints answer; each fills the counts it has. */
interface BulkResult {
  deleted?: number
  relinked?: number
  requested?: number
  verifying?: number
  updated?: number
  linked?: number
  failures?: DeleteReport['failures']
}

const NOTHING_TO_DELETE: DeletePlan = { files: [], spares: [], kept: 0 }

interface DeleteReport {
  deleted: number
  failures: { id: number; relativePath: string; message: string }[]
}

/**
 * One confirmation for a whole batch of deletions.
 *
 * The single-file flow spends a review screen and a checkbox on this, and a batch has no less at
 * stake, so the count and the paths are put in front of the user before the checkbox unlocks the
 * button. The archives go; chapter records, Wanted flags and reading history do not.
 */
function BulkDeleteModal({
  opened,
  close,
  plan,
  pending,
  onConfirm,
}: {
  opened: boolean
  close: () => void
  plan: DeletePlan
  pending: boolean
  onConfirm: () => void
}) {
  const { i18n } = useLingui()
  const [confirmed, setConfirmed] = useState(false)
  const files = [...plan.files, ...plan.spares]
  const count = files.length
  const fileCount = plan.files.length
  const spareCount = plan.spares.length
  // Every one is a spare copy, so no chapter loses anything. With other files among them that can't be
  // promised: one of those may be the copy a spare is identical to.
  const spares = fileCount === 0
  const dismiss = () => {
    setConfirmed(false)
    close()
  }

  // `plural` is the core macro, which reads the catalogue when it runs rather than subscribing.
  // `i18n.locale` in the deps is what makes these follow a language switch.
  const [title, confirmLabel] = useMemo(
    () => [
      spares
        ? plural(count, { one: 'Delete # spare copy?', other: 'Delete # spare copies?' })
        : plural(count, { one: 'Delete # archive?', other: 'Delete # archives?' }),
      plural(count, {
        one: 'I confirm permanent deletion of # archive.',
        other: 'I confirm permanent deletion of # archives.',
      }),
    ],
    [count, spares, i18n.locale],
  )
  const keptLine = plan.kept > 0 && [
    {
      effect: 'stays' as const,
      label: <Plural value={plan.kept} one="# kept copy stays" other="# kept copies stay" />,
    },
  ]

  return (
    <ConfirmDialog
      opened={opened}
      onClose={dismiss}
      title={title}
      status={
        spares || confirmed ? <Plural value={count} one="# file" other="# files" /> : <Trans>Tick the box to continue</Trans>
      }
      confirmLabel={
        spares ? (
          <Plural value={count} one="Delete spare copy" other="Delete # spare copies" />
        ) : (
          <Plural value={count} one="Delete # archive" other="Delete # archives" />
        )
      }
      confirmDisabled={!spares && !confirmed}
      loading={pending}
      onConfirm={onConfirm}
      items={
        spares
          ? [
              {
                effect: 'goes',
                label: <Plural value={count} one="# spare copy, nothing is lost" other="# spare copies, nothing is lost" />,
                note: (
                  <Trans>
                    <Plural value={count} one="No chapter reads from it" other="No chapter reads from them" />, so deleting
                    frees the space and clears the duplicate findings. This can't be undone.
                  </Trans>
                ),
              },
              ...(keptLine || []),
            ]
          : [
              {
                effect: 'goes',
                label: <Plural value={fileCount} one="# archive" other="# archives" />,
                note: (
                  <Plural
                    value={fileCount}
                    one="Its chapters show as not downloaded. This can't be undone."
                    other="Their chapters show as not downloaded. This can't be undone."
                  />
                ),
              },
              ...(spareCount > 0
                ? [
                    {
                      effect: 'goes' as const,
                      label: <Plural value={spareCount} one="# spare copy" other="# spare copies" />,
                      note: <Trans>A spare copy whose only other copy goes with these files is refused and stays.</Trans>,
                    },
                  ]
                : []),
              ...(keptLine || []),
              {
                effect: 'stays',
                label: <Trans>Chapter records, Wanted flags and reading history</Trans>,
                note: <Trans>Anything still wanted can be downloaded again.</Trans>,
              },
            ]
      }
    >
      <Stack gap="md">
        <div className="confirm-files health-delete-files">
          {files.map((file) => (
            <div key={file.id} className="confirm-file">
              {file.relativePath}
            </div>
          ))}
        </div>
        {!spares && (
          <Text size="sm" c="var(--ink-3)">
            <Trans>
              A file with an identical copy in the same series folder hands its chapters to that copy, and an
              archive already gone from disk only loses the record that says its chapters are downloaded.
            </Trans>
          </Text>
        )}
        {!spares && (
          <Checkbox checked={confirmed} onChange={(e) => setConfirmed(e.currentTarget.checked)} label={confirmLabel} />
        )}
      </Stack>
    </ConfirmDialog>
  )
}

const HIDE_LABEL: Record<HideFor, MessageDescriptor> = {
  worse: msg`Until it gets worse`,
  week: msg`For a week`,
  good: msg`For good`,
}

/** How long a hidden check stays hidden. */
function hiddenLabel(how: HideFor, until?: string | null): string {
  if (how === 'good') return t`Hidden for good`
  if (how === 'week' && until) {
    const day = formatWeekdayDate(until)
    return t`Hidden until ${day}`
  }
  return t`Hidden until it gets worse`
}

const WEEK_MS = 7 * 24 * 60 * 60 * 1000

/**
 * Hides checks, or shows them again with `null`, and offers Undo, which sends the state they had.
 * `reflowId` is the row that leaves the Needs you group with them.
 */
function useHide(checks: HealthCheck[]) {
  const change = useHideChecks()
  const back = useHideChecks({ silent: true })
  return (ids: string[], how: HideFor | null, reflowId?: string) => {
    const before = hideStateOf(ids, checks)
    const named = checks.filter((c) => ids.includes(c.id))
    if (reflowId) willLeave(reflowId)
    // `mutateAsync`, because the callbacks of `mutate` are dropped when a second one follows at once.
    change.mutateAsync([{ ids, for: how }]).then(
      () =>
        notifications.undo({
          name: named.length === 1 ? named[0].message : plural(ids.length, { one: '# check', other: '# checks' }),
          icon: how ? IconEyeOff : IconEye,
          did: how ? hiddenLabel(how, new Date(Date.now() + WEEK_MS).toISOString()) : t`Shown again`,
          onUndo: async () => {
            if (reflowId) willReturn(reflowId)
            await back.mutateAsync(before)
          },
        }),
      () => {
        if (reflowId) forget(reflowId)
      },
    )
  }
}

type Hide = ReturnType<typeof useHide>

/** The crossed-out eye at the end of a row. The first choice is the ordinary one, so it has the tick. */
function HideMenu({ onHide }: { onHide: (how: HideFor) => void }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  return (
    <Menu position="bottom-end" withinPortal sheetTitle={t`Hide this problem`}>
      <Menu.Target>
        <ActionIcon variant="default" size={30} className="health-hide" aria-label={t`Hide this problem`} data-tip={t`Hide`}>
          <IconEyeOff size={16} />
        </ActionIcon>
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

/**
 * The checks the Needs you group on top doesn't have: problems nobody can settle, then what is hidden,
 * then the passing ones by the area they came from.
 *
 * Passing checks stay behind the "Show passing" switch and not because they are uninteresting:
 * there is one per root folder, per probed service and per scheduled job, so a healthy instance
 * shows a screenful of green rows and the ones that matter are lost in them. Hidden problems stay in
 * the list, since the decision was "stop telling me", not "this is fine".
 */
function ChecksPanel({
  checks,
  needs,
  loading,
  run,
  hide,
}: {
  checks: HealthCheck[]
  needs: NeedsYouEntry[]
  loading: boolean
  run: (path: string, body?: object) => void
  hide: Hide
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [showPassing, setShowPassing] = useState(false)
  const panel = useRef<HTMLDivElement>(null)
  // A row that is hidden or shown again moves to another part of the list and takes the focus along.
  const moved = useRef<string | null>(null)
  useEffect(() => {
    const id = moved.current
    if (!id || document.activeElement !== document.body) return
    moved.current = null
    panel.current
      ?.querySelector<HTMLElement>(`[data-check="${CSS.escape(id)}"] .health-hide`)
      ?.focus({ preventScroll: true })
  }, [checks])
  const change = (ids: string[], how: HideFor | null) => {
    moved.current = ids[0]
    hide(ids, how)
  }
  const { open, hidden, passing } = splitChecks(checks, needs)
  const worstFirst = [...open].sort((a, b) => Number(tone(b.status) === 'danger') - Number(tone(a.status) === 'danger'))
  const shownPassing = showPassing ? passing : []
  const categories = Array.from(new Set(shownPassing.map((c) => c.category)))
  // What the panel lists, not the passing checks it hides.
  const shownChecks = open.length + hidden.length + shownPassing.length
  const everyOpen = checks.filter(isOpenIssue).map((c) => c.id)

  const rows = (list: HealthCheck[]) =>
    collapseByType(list).map((item) =>
      Array.isArray(item) ? (
        <CheckGroup key={checkType(item[0].id)} checks={item} run={run} hide={change} />
      ) : (
        <CheckRow key={item.id} check={item} run={run} hide={change} />
      ),
    )

  return (
    <Stack gap="sm" ref={panel}>
      <SectionHeader
        icon={IconStethoscope}
        title={t`System checks`}
        count={shownChecks > 0 ? shownChecks : undefined}
        action={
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
        }
      />
      <Panel p="lg">
        {loading ? (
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
        ) : checks.length === 0 ? (
          <EmptyState compact mood="asleep" title={t`No checks yet`} />
        ) : shownChecks === 0 && needs.length === 0 ? (
          <EmptyState compact mood="pleased" title={t`Everything is passing`} />
        ) : (
          shownChecks === 0 && (
            <Text size="sm" c="var(--ink-3)">
              <Trans>Every other check is passing.</Trans>
            </Text>
          )
        )}
        {!loading && (
          <>
            {open.length > 0 && <div className="health-group">{rows(worstFirst)}</div>}
            {hidden.length > 0 && (
              <div className="health-group">
                <CheckHeading icon={IconEyeOff} title={t`Hidden`} count={hidden.length} />
                {rows(hidden)}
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
                  {rows(list)}
                </div>
              )
            })}
          </>
        )}
      </Panel>
    </Stack>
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
  run: (path: string, body?: object) => void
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
  run: (path: string, body?: object) => void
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
function AffectedSeries({ source, progress }: { source: string; progress?: boolean }) {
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

/** Holds the review dialogs' place while the file or operation loads. */
function ReviewSkeleton() {
  return (
    <Stack gap="md" aria-hidden>
      <Skeleton h={14} w="50%" />
      <Skeleton h={10} w="80%" />
      <Skeleton h={120} />
    </Stack>
  )
}

function FileReview({
  id,
  close,
  openFile,
  openOperation,
}: {
  id: number
  close: () => void
  openFile: (id: number) => void
  openOperation: (id: number) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { data, error } = useHealthData<FileDetail>(`/files/${id}`)
  const action = useHealthAction()
  // Automatic by default: the reviewer usually wants "get me a good copy", and picking a source by
  // hand also turns off the fallback, which is rarely what they meant.
  const [mapping, setMapping] = useState<string>(AUTOMATIC)
  // A negative size is how the scanner records "the file was not there".
  const gone = (data?.file.size ?? 0) < 0
  const pageCount = data?.analysis.pages.length ?? 0
  const sourceNames = data?.mappings.map((m) => m.sourceName).join(', ') || t`the series' sources`
  const duplicate = (data?.copies.length ?? 0) > 1
  const lead = data ? leadPanel(data) : null
  // A lead panel already answers what to do; picking a source by hand or deleting through a review
  // is the exception, so it waits behind a toggle.
  const [moreOpen, setMoreOpen] = useState(false)
  // Every fix is refused while the folder is away, so the panel above says so and nothing is offered.
  const held = lead === 'missing' && !!data?.rootOffline
  const showActions = !held && (!lead || moreOpen)
  // When the file it would compete with is this file's own twin, the unlinked comparison only
  // repeats the duplicate panel.
  const counterparts = data?.match?.counterparts ?? []
  const twinOnly =
    duplicate && counterparts.length > 0 && counterparts.every((c) => c.contentHash === data?.file.contentHash)
  const span = data ? chapterSpan(data.chapters) : null

  return (
    <Modal
      opened
      onClose={close}
      title={<ModalHeading title={t`Review archive`} />}
      size={MODAL_SIZE.xwide}
      phone="full"
    >
      <Stack gap="lg">
        {(error ?? action.error) && <Note tone="danger" role="alert">{(error ?? action.error)?.message}</Note>}
        {!data ? (
          <ReviewSkeleton />
        ) : (
          <>
          {lead === 'duplicate' && <DuplicatePanel detail={data} openFile={openFile} close={close} />}
          {lead === 'missing' && (
            <MissingPanel detail={data} openFile={openFile} openOperation={openOperation} close={close} />
          )}
          {lead === 'damaged' && <DamagedPanel detail={data} openOperation={openOperation} />}
          {lead === 'size' && <SizePanel detail={data} />}
          {lead === 'unreadable' && <UnreadablePanel detail={data} />}
          {data.match && !twinOnly && (
            <UnlinkedPanel
              file={data.file}
              analysis={data.analysis}
              match={data.match}
              action={action}
              openFile={openFile}
            />
          )}
          <div className="health-review">
            <div className="health-review-column">
              <Panel p="md">
                <Text fw={600} component="div">
                  <MonoValue value={data.file.relativePath} copy />
                </Text>
                <Text component="div" size="sm" c="var(--ink-3)" mt={4}>
                  <MetaList
                    items={[
                      bytes(data.file.size, t`Missing`),
                      <Plural key="pages" value={pageCount} one="# page" other="# pages" />,
                      ...(data.analysis.status === 'complete' && !data.analysis.verified
                        ? [t`Scanned, not read in full`]
                        : [
                            renderLabel(STATUS_LABEL[data.analysis.status] ?? data.analysis.status),
                            data.analysis.verified ? <Trans key="read">contents read</Trans> : <Trans key="read">indexed only</Trans>,
                          ]),
                    ]}
                  />
                </Text>
                <Text size="xs" c="var(--ink-4)" mt={4} style={{ overflowWrap: 'anywhere' }}>
                  SHA-256: {data.file.contentHash ?? <Trans>Unavailable</Trans>}
                </Text>
                {data.analysis.problems
                  .filter((p) => p.kind === 'incomplete')
                  .map((p, i) => (
                    <Text key={i} size="xs" c="var(--info)" mt={4}>
                      {p.message}
                    </Text>
                  ))}
                <Text size="sm" c="var(--ink-3)" mt="sm">
                  <Trans>Affected chapters:</Trans>{' '}
                  {span ?? (data.chapters.map((c) => c.title ?? c.id).join(', ') || <Trans>None linked</Trans>)}
                </Text>
                <Divider my="md" color="var(--hairline)" />
                <Group gap="xs">
                  {data.file.seriesId && (
                    <Button component={Link} to={`/series/${data.file.seriesId}`} size="xs" variant="default">
                      <Trans>Open series</Trans>
                    </Button>
                  )}
                  {!data.file.chapterFileId && (
                    <Button component={Link} to="/import" size="xs" variant="default">
                      <Trans>Import archive</Trans>
                    </Button>
                  )}
                  <Button
                    size="xs"
                    variant="default"
                    onClick={() => action.mutate({ path: '/scans', body: { fileIds: [id], force: true } })}
                  >
                    <Trans>Rescan</Trans>
                  </Button>
                  {!data.analysis.verified && (
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={<IconPhotoScan size={16} />}
                      onClick={() =>
                        action.mutate({ path: '/scans', body: { fileIds: [id], force: true, verify: true } })
                      }
                    >
                      <Trans>Verify this file</Trans>
                    </Button>
                  )}
                </Group>
              </Panel>

              {data.findings.map((f) => (
                <Panel key={f.id} p="md">
                  <Group gap="sm" align="flex-start" wrap="nowrap">
                    <Status value={f.severity} />
                    <Text size="sm">{f.message}</Text>
                  </Group>
                  <Group mt="sm" gap="xs">
                    <Text size="xs" c="var(--ink-4)">
                      {renderLabel(STATUS_LABEL[f.state] ?? f.state)}
                    </Text>
                    {['acknowledged', 'ignored', 'open']
                      .filter((s) => s !== f.state)
                      .map((state) => (
                        <Button
                          key={state}
                          size="xs"
                          variant="default"
                          onClick={() =>
                            action.mutate({ path: `/findings/${f.id}`, method: 'PUT', body: { version: f.version, state } })
                          }
                        >
                          {state === 'open' ? (
                            <Trans>Reopen</Trans>
                          ) : state === 'ignored' ? (
                            <Trans>Ignore this version</Trans>
                          ) : (
                            <Trans>Acknowledge</Trans>
                          )}
                        </Button>
                      ))}
                  </Group>
                </Panel>
              ))}

              {!data.analysis.verified && (
                <Note tone="neutral">
                  <Trans>Not verified yet. Replacing or deleting this file needs a verify first.</Trans>
                </Note>
              )}
            </div>

            <div className="health-review-column">
              {lead && !held && (
                <Panel p="md">
                  <Button
                    variant="subtle"
                    size="xs"
                    px={0}
                    aria-expanded={moreOpen}
                    rightSection={
                      <IconChevronDown size={16} className="health-disclosure-chevron" data-open={moreOpen || undefined} />
                    }
                    onClick={() => setMoreOpen((open) => !open)}
                  >
                    <Trans>Other actions</Trans>
                  </Button>
                  <Text size="xs" c="var(--ink-4)" mt={4}>
                    <Trans>
                      Pick the source a replacement comes from, or delete the file through a review.
                    </Trans>
                  </Text>
                </Panel>
              )}
              <Collapse expanded={showActions} keepMounted={false}>
              <Stack gap="md">
              <Panel p="md">
                <PanelTitle icon={IconCloudDownload}>
                  <Trans>Request replacement</Trans>
                </PanelTitle>
                <Select
                  aria-label={t`Request replacement`}
                  allowDeselect={false}
                  value={mapping}
                  onChange={(value) => setMapping(value ?? AUTOMATIC)}
                  data={[
                    { value: AUTOMATIC, label: t`Automatic (source priority)` },
                    ...data.mappings.map((m) => {
                      const { sourceName, priority } = m
                      return { value: String(m.id), label: t`${sourceName} (priority ${priority})` }
                    }),
                  ]}
                />
                <Button
                  mt="sm"
                  fullWidth
                  variant={lead ? 'default' : 'filled'}
                  disabled={data.chapters.length === 0 || data.mappings.length === 0}
                  loading={action.isPending && action.variables?.path === '/repairs'}
                  onClick={() =>
                    action.mutate(
                      {
                        path: '/repairs',
                        body: {
                          fileId: id,
                          version: data.file.version,
                          sourceMappingId: mapping === AUTOMATIC ? null : Number(mapping),
                        },
                      },
                      { onSuccess: (op) => openOperation(op.id) },
                    )
                  }
                >
                  <Trans>Download candidate for review</Trans>
                </Button>
                <Text size="xs" c="var(--ink-4)" mt="sm">
                  {mapping === AUTOMATIC ? (
                    <Trans>Tries {sourceNames} in priority order. Choosing one source pins it, with no fallback.</Trans>
                  ) : (
                    <Trans>
                      Only this source is tried. Nothing falls back to another one, so the request fails rather
                      than fetching from somewhere you did not pick.
                    </Trans>
                  )}
                </Text>
                <Text size="xs" c="var(--ink-4)" mt="xs">
                  <Trans>
                    All chapters sharing this archive must have a candidate. The original stays in place until
                    you approve application.
                  </Trans>
                </Text>
              </Panel>

              <Panel p="md">
                <PanelTitle icon={gone ? IconRowRemove : IconTrash}>
                  {gone ? <Trans>Clear the record</Trans> : <Trans>Remove archive</Trans>}
                </PanelTitle>
                <Text size="xs" c="var(--ink-4)" mb="sm">
                  {gone ? (
                    <Trans>
                      The file is already off the disk, so nothing is deleted. This drops the record that still
                      says the chapters are downloaded, which is why they read as available on the series page.
                    </Trans>
                  ) : (
                    <Trans>Opens a deletion review. Nothing is removed until you confirm it there.</Trans>
                  )}
                </Text>
                <Button
                  color="var(--danger)"
                  variant="light"
                  fullWidth
                  leftSection={<IconTrash size={16} />}
                  loading={action.isPending && action.variables?.path === '/deletions/preview'}
                  onClick={() =>
                    action.mutate(
                      { path: '/deletions/preview', body: { fileId: id, version: data.file.version } },
                      { onSuccess: (op) => openOperation(op.id) },
                    )
                  }
                >
                  {gone ? <Trans>Review record removal</Trans> : <Trans>Review permanent deletion</Trans>}
                </Button>
              </Panel>
              </Stack>
              </Collapse>
            </div>
          </div>
          </>
        )}
      </Stack>
    </Modal>
  )
}

/** Finding kinds a new copy fixes: the archive's own bytes are wrong. Mirrors HealthController.Damage. */
const DAMAGE = ['corrupt', 'damagedImage', 'empty', 'noPages']

type Lead = 'duplicate' | 'missing' | 'damaged' | 'size' | 'unreadable'

/** Which answer the review opens with: the most pressing finding that has one. */
function leadPanel(detail: FileDetail): Lead | null {
  const open = new Set(detail.findings.filter((f) => f.state !== 'resolved').map((f) => f.kind))
  if (detail.copies.length > 1) return 'duplicate'
  if (detail.file.size < 0 && detail.file.chapterFileId) return 'missing'
  if (DAMAGE.some((k) => open.has(k))) return 'damaged'
  if (open.has('sizeMismatch')) return 'size'
  if (open.has('unreadable')) return 'unreadable'
  return null
}

const isPdf = (path: string) => path.toLowerCase().endsWith('.pdf')

const MOVE_EVIDENCE: Record<MoveEvidence, MessageDescriptor> = {
  identical: msg`Same bytes as before`,
  samePages: msg`Same pages; only the metadata changed`,
  likely: msg`Same page count and nearly the same size`,
  nameOnly: msg`Only the file name matches`,
}

/**
 * A file chapters read from is gone. First: did it just move? A renamed or reorganised folder
 * leaves the same file under a new path, and relinking keeps everything. Then the two ways to let
 * it go: fetch it again (a replacement, so the chapters keep their record until the new copy is in)
 * or clear the record, saying plainly what that does to Wanted chapters.
 */
function MissingPanel({
  detail,
  openFile,
  openOperation,
  close,
}: {
  detail: FileDetail
  openFile: (id: number) => void
  openOperation: (id: number) => void
  close: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const action = useHealthAction()
  const [confirming, setConfirming] = useState<'relink' | 'clear' | null>(null)
  const { file, moved, chapters, mappings } = detail
  const span = chapterSpan(chapters) ?? plural(chapters.length, { one: '# chapter', other: '# chapters' })
  const wanted = chapters.some((c) => c.wanted)
  const targetPath = moved?.targetPath ?? ''
  const weak = moved?.evidence === 'nameOnly'
  const canFetch = mappings.length > 0 && chapters.length > 0 && !isPdf(file.relativePath)

  const relink = () =>
    moved &&
    action.mutate(
      {
        path: '/moves',
        body: { fileId: file.id, version: file.version, targetId: moved.targetId, targetVersion: moved.targetVersion, allowWeak: weak },
      },
      {
        onSuccess: () => {
          notifications.show({ color: 'var(--ok)', message: plural(chapters.length, {
            one: `Relinked. ${span} reads from ${targetPath} again.`,
            other: `Relinked. ${span} read from ${targetPath} again.`,
          }) })
          close()
        },
        // The error shows under the panel, which the confirm would cover.
        onError: () => setConfirming(null),
      },
    )
  const clear = () =>
    action.mutate(
      { path: '/deletions', body: { fileId: file.id, version: file.version, confirmed: true } },
      {
        onSuccess: () => {
          notifications.show({ color: 'var(--ok)', message: t`Cleared the record` })
          close()
        },
        onError: () => setConfirming(null),
      },
    )

  if (detail.rootOffline)
    return (
      <Panel p="md">
        <PanelTitle icon={IconClock}>
          <Trans>File is on hold</Trans>
        </PanelTitle>
        <Group justify="space-between" gap="sm">
          <Text size="sm" c="var(--ink-3)">
            <Trans>Its library folder is offline, so Maki can't tell if the file is really gone.</Trans>
          </Text>
          <Button
            size="xs"
            variant="default"
            leftSection={<IconRefresh size={16} />}
            loading={action.isPending}
            onClick={() => action.mutate({ path: '/refresh', body: {} })}
          >
            <Trans>Check again</Trans>
          </Button>
        </Group>
        {action.error && (
          <Note tone="danger" role="alert" mt>
            {action.error.message}
          </Note>
        )}
      </Panel>
    )

  return (
    <Panel p="md">
      <Group justify="space-between" align="center" wrap="nowrap" className="panel-title-row">
        <PanelTitle icon={IconFileOff}>
          <Trans>File is gone from disk</Trans>
        </PanelTitle>
        <Badge variant="light" color="var(--neutral)">
          {span}
        </Badge>
      </Group>
      <Text size="sm" c="var(--ink-3)" mb="md">
        {plural(chapters.length, {
          one: `${span} still reads from this file, so it shows as downloaded but cannot be opened.`,
          other: `${span} still read from this file, so they show as downloaded but cannot be opened.`,
        })}
      </Text>

      {moved && (
        <div className="health-copy" data-this>
          <div className="health-copy-head">
            <span className="health-copy-role" data-role={weak ? 'spare' : 'keep'}>
              {weak ? <Trans>Possible match</Trans> : <Trans>Found</Trans>}
            </span>
            <MonoValue value={moved.targetPath} copy fz="var(--type-meta)" />
            <Button size="compact-xs" variant="subtle" onClick={() => openFile(moved.targetId)}>
              <Trans>Open</Trans>
            </Button>
          </div>
          <Text component="div" size="xs" c="var(--ink-3)">
            <MetaList
              items={[
                renderLabel(MOVE_EVIDENCE[moved.evidence]),
                <Plural key="pages" value={moved.targetPages} one="# page" other="# pages" />,
                bytes(moved.targetSize, t`Missing`),
              ]}
            />
          </Text>
        </div>
      )}

      <div className="health-copy-actions">
        <Group gap="xs">
          {moved && (
            <Button
              leftSection={<IconLink size={16} />}
              loading={action.isPending && action.variables?.path === '/moves'}
              onClick={() => (weak ? setConfirming('relink') : relink())}
            >
              <Trans>Relink to this file</Trans>
            </Button>
          )}
          <Button
            variant={moved ? 'default' : 'filled'}
            leftSection={<IconDownload size={16} />}
            disabled={!canFetch}
            loading={action.isPending && action.variables?.path === '/repairs'}
            onClick={() =>
              action.mutate(
                { path: '/repairs', body: { fileId: file.id, version: file.version, sourceMappingId: null } },
                { onSuccess: (op) => openOperation(op.id) },
              )
            }
          >
            <Trans>Download it again</Trans>
          </Button>
          <Button color="var(--danger)" variant="light" onClick={() => setConfirming('clear')}>
            <Trans>Clear the record</Trans>
          </Button>
        </Group>
      </div>
      <ConfirmDialog
        opened={confirming === 'relink'}
        onClose={() => setConfirming(null)}
        tone="default"
        icon={IconLink}
        title={t`Relink ${span} to this file?`}
        confirmLabel={t`Relink ${span}`}
        loading={action.isPending}
        onConfirm={relink}
      >
        <Trans>
          Only the name matches, so open the file and check it is the same chapter first. Relinking points {span}{' '}
          at {targetPath}.
        </Trans>
      </ConfirmDialog>
      <ConfirmDialog
        opened={confirming === 'clear'}
        onClose={() => setConfirming(null)}
        title={t`Clear the record for ${span}?`}
        confirmLabel={t`Clear the record`}
        loading={action.isPending}
        onConfirm={clear}
      >
        {wanted
          ? plural(chapters.length, {
              one: `${span} will show as not downloaded. It is still wanted, so automation may download it again. This can't be undone.`,
              other: `${span} will show as not downloaded. They are still wanted, so automation may download them again. This can't be undone.`,
            })
          : plural(chapters.length, {
              one: `${span} will show as not downloaded, and nothing downloads it again on its own. This can't be undone.`,
              other: `${span} will show as not downloaded, and nothing downloads them again on its own. This can't be undone.`,
            })}
      </ConfirmDialog>
      {!canFetch && (
        <Text size="xs" c="var(--ink-4)" mt="xs">
          {isPdf(file.relativePath) ? (
            <Trans>A PDF cannot be fetched from a source again.</Trans>
          ) : (
            <Trans>No source is enabled for this series, so there is nowhere to download it from.</Trans>
          )}
        </Text>
      )}
      {action.error && (
        <Note tone="danger" role="alert" mt>
          {action.error.message}
        </Note>
      )}
    </Panel>
  )
}

/**
 * The archive's own bytes are wrong, and a fresh copy is the fix. A file only indexed so far is
 * read in full first (the server needs its hash to replace it), and if that read finds nothing
 * wrong after all, no download is started.
 */
function DamagedPanel({ detail, openOperation }: { detail: FileDetail; openOperation: (id: number) => void }) {
  const { t } = useLingui()
  const action = useHealthAction()
  const { file, findings, chapters, mappings, analysis } = detail
  const span = chapterSpan(chapters)
  const problems = findings.filter((f) => f.state !== 'resolved' && DAMAGE.includes(f.kind))
  const pdf = isPdf(file.relativePath)
  const canFetch = mappings.length > 0 && chapters.length > 0 && !pdf

  return (
    <Panel p="md">
      <Group justify="space-between" align="center" wrap="nowrap" className="panel-title-row">
        <PanelTitle icon={IconFileZip}>
          <Trans>Archive is damaged</Trans>
        </PanelTitle>
        {span && (
          <Badge variant="light" color="var(--neutral)">
            {span}
          </Badge>
        )}
      </Group>
      <Stack gap={4} mb="md">
        {problems.map((p) => (
          <Group key={p.id} gap="sm" wrap="nowrap" align="flex-start">
            <Status value={p.severity} />
            <Text size="sm">{p.message}</Text>
          </Group>
        ))}
      </Stack>
      {pdf ? (
        <Text size="sm" c="var(--ink-3)">
          <Trans>
            A PDF was placed as it is, so there is no source to fetch it from again. Replace the file by hand, or
            delete it under Other actions.
          </Trans>
        </Text>
      ) : chapters.length === 0 ? (
        <Text size="sm" c="var(--ink-3)">
          <Trans>No chapter reads from this file, so there is nothing to download in its place.</Trans>
        </Text>
      ) : (
        <>
          <Text size="sm" c="var(--ink-3)" mb="sm">
            {analysis.verified ? (
              <Trans>
                A new copy is downloaded from the series' sources and shown to you before it replaces this one.
              </Trans>
            ) : (
              <Trans>
                This file has only been indexed. It is read in full first, and a new copy is only downloaded if that
                read confirms the damage.
              </Trans>
            )}
          </Text>
          <Button
            leftSection={<IconDownload size={16} />}
            disabled={!canFetch}
            loading={action.isPending}
            onClick={() =>
              action.mutate(
                { path: '/repairs/auto', body: { fileId: file.id, version: file.version } },
                {
                  onSuccess: (result) => {
                    const answer = result as unknown as { state: 'clean' | 'requested'; operation: HealthOperation | null }
                    if (answer.operation) openOperation(answer.operation.id)
                    else
                      notifications.show({
                        color: 'var(--ok)',
                        message: t`Read every page: nothing is wrong with this file after all.`,
                      })
                  },
                },
              )
            }
          >
            <Trans>Get a new copy</Trans>
          </Button>
          {mappings.length === 0 && (
            <Text size="xs" c="var(--ink-4)" mt="xs">
              <Trans>No source is enabled for this series, so there is nowhere to download it from.</Trans>
            </Text>
          )}
        </>
      )}
      {action.error && (
        <Note tone="danger" role="alert" mt>
          {action.error.message}
        </Note>
      )}
    </Panel>
  )
}

/** The record's size disagrees with the file: something outside Maki rewrote it. The fix is the record. */
function SizePanel({ detail }: { detail: FileDetail }) {
  const { t } = useLingui()
  const action = useHealthAction()
  const { file, recordSize } = detail
  const recorded = recordSize == null ? t`Unknown` : formatBytes(recordSize)
  const onDisk = bytes(file.size, t`Missing`)

  return (
    <Panel p="md">
      <PanelTitle icon={IconPencil}>
        <Trans>File changed outside Maki</Trans>
      </PanelTitle>
      <Text size="sm" c="var(--ink-3)" mb="md">
        <Trans>
          Maki's record says {recorded}, the file on disk is {onDisk}. Usually a tagger or another library tool
          rewrote its metadata. Updating the record makes Maki measure the file again; the file itself is not
          touched.
        </Trans>
      </Text>
      <Button
        leftSection={<IconRefresh size={16} />}
        loading={action.isPending}
        onClick={() =>
          action.mutate(
            { path: '/records/refresh', body: { fileIds: [file.id] } },
            { onSuccess: () => notifications.show({ color: 'var(--ok)', message: t`Maki's record now matches the file on disk.` }) },
          )
        }
      >
        <Trans>Update the record</Trans>
      </Button>
      {action.error && (
        <Note tone="danger" role="alert" mt>
          {action.error.message}
        </Note>
      )}
    </Panel>
  )
}

/** Maki could not open the file at all. Nothing here can fix permissions or a mount, so it says where to look. */
function UnreadablePanel({ detail }: { detail: FileDetail }) {
  const action = useHealthAction()
  const { file, findings } = detail
  const message = findings.find((f) => f.kind === 'unreadable' && f.state !== 'resolved')?.message

  return (
    <Panel p="md">
      <PanelTitle icon={IconLock}>
        <Trans>Maki cannot open this file</Trans>
      </PanelTitle>
      {message && (
        <Text size="sm" mb="xs">
          {message}
        </Text>
      )}
      <Text size="sm" c="var(--ink-3)" mb="md">
        <Trans>
          The file is there but could not be read. Check that the account Maki runs as can read it, and that the
          drive or share it is on is mounted, then rescan.
        </Trans>
      </Text>
      <Button
        variant="default"
        leftSection={<IconRefresh size={16} />}
        loading={action.isPending}
        onClick={() => action.mutate({ path: '/scans', body: { fileIds: [file.id], force: true } })}
      >
        <Trans>Rescan</Trans>
      </Button>
      {action.error && (
        <Note tone="danger" role="alert" mt>
          {action.error.message}
        </Note>
      )}
    </Panel>
  )
}

/**
 * Byte-identical copies of this archive, and the one action they usually need.
 *
 * The finding sits on every copy, so the panel first says which copy stays (the one chapters read
 * from) and which are spare. Deleting a spare loses nothing, so it asks through ConfirmDialog rather
 * than a review screen. Deleting the kept copy instead is offered only when its chapters have
 * somewhere to go: an identical copy in the same series folder takes them over.
 */
function DuplicatePanel({ detail, openFile, close }: { detail: FileDetail; openFile: (id: number) => void; close: () => void }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const action = useHealthAction()
  const [confirming, setConfirming] = useState<'spares' | 'self' | null>(null)
  // The error shows under the panel, which the confirm would cover.
  const closeConfirm = () => setConfirming(null)
  const [failures, setFailures] = useState<DeleteReport['failures']>([])
  const { file, copies, relinkTo, chapters } = detail
  const self = copies.find((c) => c.id === file.id)
  const selfSpare = self?.spare ?? false
  const spares = selfSpare ? copies.filter((c) => c.id === file.id) : copies.filter((c) => c.spare)
  const spareCount = spares.length
  const copyCount = copies.length
  const allKept = copies.every((c) => c.kept)
  const relinkPath = relinkTo?.relativePath ?? ''
  const span = chapterSpan(chapters) ?? plural(chapters.length, { one: '# chapter', other: '# chapters' })

  const finish = (message: string, deletedSelf: boolean) => {
    notifications.show({ color: 'var(--ok)', message })
    setConfirming(null)
    if (deletedSelf) close()
  }
  const deleteSpares = () => {
    if (spares.length === 1) {
      const [only] = spares
      action.mutate(
        { path: '/deletions', body: { fileId: only.id, version: only.version, confirmed: true, spare: true } },
        { onSuccess: () => finish(t`Deleted the spare copy`, selfSpare), onError: closeConfirm },
      )
      return
    }
    action.mutate(
      {
        path: '/deletions/bulk',
        body: { files: spares.map((c) => ({ fileId: c.id, version: c.version })), confirmed: true, spares: true },
      },
      {
        onSuccess: (result) => {
          const report = result as unknown as DeleteReport
          const { deleted } = report
          setFailures(report.failures)
          if (report.failures.length === 0)
            finish(plural(deleted, { one: 'Deleted # spare copy', other: 'Deleted # spare copies' }), false)
          else setConfirming(null)
        },
        onError: closeConfirm,
      },
    )
  }
  const deleteSelf = () =>
    action.mutate(
      { path: '/deletions', body: { fileId: file.id, version: file.version, confirmed: true } },
      {
        onSuccess: () => finish(t`Deleted this copy. Its chapters now read from ${relinkPath}.`, true),
        onError: closeConfirm,
      },
    )

  return (
    <Panel p="md">
      <Group justify="space-between" align="center" wrap="nowrap" className="panel-title-row">
        <PanelTitle icon={IconCopy}>
          <Trans>Identical copies</Trans>
        </PanelTitle>
        <Badge variant="light" color="var(--neutral)">
          <Plural value={copyCount} one="# copy" other="# copies" />
        </Badge>
      </Group>

      <Text size="sm" c="var(--ink-3)" mb="md">
        {selfSpare ? (
          <Trans>
            This file is byte for byte the same as the copy marked Keep, and no chapter reads from it. Deleting it
            loses nothing.
          </Trans>
        ) : spareCount > 0 ? (
          <Plural
            value={spareCount}
            one="One other file is byte for byte the same as this one, and no chapter reads from it. Deleting it loses nothing."
            other="# other files are byte for byte the same as this one, and no chapter reads from them. Deleting them loses nothing."
          />
        ) : allKept ? (
          <Trans>
            Every copy backs chapters of its own, so deleting any of them takes the file away from those chapters.
            Open a copy to compare it before deciding.
          </Trans>
        ) : (
          <Trans>The other copy is no longer on disk. Open it to clear its record.</Trans>
        )}
      </Text>

      <ul className="health-copies">
        {copies.map((copy) => {
          const role = copyRole(copy)
          const isThis = copy.id === file.id
          const reads = chapterSpan(copy.chapters) ?? String(copy.chapters.length)
          return (
            <li key={copy.id} className="health-copy" data-this={isThis || undefined}>
              <div className="health-copy-head">
                <span className="health-copy-role" data-role={role}>
                  {renderLabel(COPY_ROLE[role])}
                </span>
                <MonoValue value={copy.relativePath} copy fz="var(--type-meta)" />
                {isThis ? (
                  <Text size="xs" c="var(--ink-4)">
                    <Trans>This file</Trans>
                  </Text>
                ) : (
                  <Button size="compact-xs" variant="subtle" onClick={() => openFile(copy.id)}>
                    <Trans>Open</Trans>
                  </Button>
                )}
              </div>
              <Text component="div" size="xs" c="var(--ink-3)">
                <MetaList
                  items={[
                    copy.missing ? (
                      <Trans key="disk">Gone from disk</Trans>
                    ) : copy.chapters.length > 0 ? (
                      <Trans key="reads">Chapters read from it: {reads}</Trans>
                    ) : (
                      <Trans key="reads">No chapter reads from it</Trans>
                    ),
                    copy.rootPath && copy.rootPath !== self?.rootPath ? copy.rootPath : null,
                    copy.missing ? null : bytes(copy.size, t`Missing`),
                  ]}
                />
              </Text>
            </li>
          )
        })}
      </ul>

      {failures.length > 0 && (
        <Note tone="danger" role="alert" mt>
          {failures.map((failure) => (
            <Text key={failure.id} size="xs" style={{ overflowWrap: 'anywhere' }}>
              {failure.relativePath}: {failure.message}
            </Text>
          ))}
        </Note>
      )}

      {spareCount > 0 && (
        <div className="health-copy-actions">
          <Button color="var(--danger)" variant="light" leftSection={<IconTrash size={16} />} onClick={() => setConfirming('spares')}>
            {selfSpare ? (
              <Trans>Delete this copy</Trans>
            ) : (
              <Plural value={spareCount} one="Delete the spare copy" other="Delete # spare copies" />
            )}
          </Button>
        </div>
      )}

      {self?.kept && relinkTo && (
        <div className="health-copy-actions">
          <Button variant="subtle" size="xs" px={0} onClick={() => setConfirming('self')}>
            <Trans>Keep the other copy and delete this one instead</Trans>
          </Button>
        </div>
      )}

      <ConfirmDialog
        opened={confirming === 'spares'}
        onClose={() => setConfirming(null)}
        title={
          selfSpare ? (
            <Trans>Delete this spare copy?</Trans>
          ) : (
            <Plural value={spareCount} one="Delete the spare copy?" other="Delete # spare copies?" />
          )
        }
        confirmLabel={
          selfSpare ? (
            <Trans>Delete this copy</Trans>
          ) : (
            <Plural value={spareCount} one="Delete spare copy" other="Delete # spare copies" />
          )
        }
        loading={action.isPending}
        onConfirm={deleteSpares}
      >
        {selfSpare ? (
          <Trans>The kept copy stays and no chapter changes. This can't be undone.</Trans>
        ) : (
          <Trans>This file stays and no chapter changes. This can't be undone.</Trans>
        )}
      </ConfirmDialog>
      <ConfirmDialog
        opened={confirming === 'self'}
        onClose={() => setConfirming(null)}
        title={<Trans>Delete this copy?</Trans>}
        confirmLabel={<Trans>Delete this copy</Trans>}
        loading={action.isPending}
        onConfirm={deleteSelf}
      >
        {plural(chapters.length, {
          one: `${span} then reads from ${relinkPath}, so nothing becomes unavailable. This can't be undone.`,
          other: `${span} then read from ${relinkPath}, so nothing becomes unavailable. This can't be undone.`,
        })}
      </ConfirmDialog>

      {action.error && (
        <Note tone="danger" role="alert" mt>
          {action.error.message}
        </Note>
      )}
    </Panel>
  )
}

/**
 * What to do about an archive that backs no chapter.
 *
 * The finding alone cannot tell the two cases apart, and they want opposite actions: when a rival
 * file already holds the chapter this is a duplicate to judge, and when nothing holds it the
 * archive is one click from being part of the library. So the panel answers that first, and only
 * then offers the tool for whichever case it is.
 */
function UnlinkedPanel({
  file,
  analysis,
  match,
  action,
  openFile,
}: {
  file: HealthFile
  analysis: Analysis
  match: UnlinkedMatch
  action: ReturnType<typeof useHealthAction>
  openFile: (id: number) => void
}) {
  const { t } = useLingui()
  const { seriesId, seriesTitle, chapters, counterparts, labelKind, number, volumeEnd, recognized } = match
  const chapterCount = chapters.length
  // Its own inline wording rather than `label.toLowerCase()`: case is not a transformation that
  // survives translation, and a language that capitalizes the noun regardless of position needs its
  // own lower-case message.
  const label =
    labelKind === 'chapter'
      ? t`Chapter ${number}`
      : labelKind === 'volumes'
        ? t`Volumes ${number}-${volumeEnd}`
        : labelKind === 'volume'
          ? t`Volume ${number}`
          : t`Unrecognized name`
  const lowerLabel =
    labelKind === 'chapter'
      ? t`chapter ${number}`
      : labelKind === 'volumes'
        ? t`volumes ${number}-${volumeEnd}`
        : labelKind === 'volume'
          ? t`volume ${number}`
          : t`unrecognized name`
  const importable = seriesId != null && chapterCount > 0 && counterparts.length === 0

  return (
    <Panel p="md">
      <Group justify="space-between" align="center" wrap="nowrap" className="panel-title-row">
        <PanelTitle icon={IconLinkOff}>
          <Trans>Not linked to any chapter</Trans>
        </PanelTitle>
        <Badge variant="light" color="var(--neutral)">
          {label}
        </Badge>
      </Group>

      {seriesId != null && (
        <Text size="sm" c="var(--ink-3)" mb="sm">
          {chapterCount > 0 ? (
            <Trans>
              Sits in{' '}
              <Anchor component={Link} to={`/series/${seriesId}`}>
                {seriesTitle}
              </Anchor>{' '}
              and parses to <Plural value={chapterCount} one="1 chapter" other="# chapters" /> in it.
            </Trans>
          ) : (
            <Trans>
              Sits in{' '}
              <Anchor component={Link} to={`/series/${seriesId}`}>
                {seriesTitle}
              </Anchor>
              .
            </Trans>
          )}
        </Text>
      )}

      {!recognized && (
        <Note tone="warn">
          <Trans>
            The file name carries no chapter or volume number, so nothing can be matched to it. Rename it to
            the library's naming format and rescan, or link it by hand from the series' Files tab.
          </Trans>
        </Note>
      )}

      {recognized && seriesId == null && (
        <Note tone="warn">
          <Trans>
            This archive is not inside any series folder in its root, so there is no series to import it into.
            Move it into the right folder and rescan, or use the Import page to bring in the folder it lives in.
          </Trans>
        </Note>
      )}

      {recognized && seriesId != null && chapterCount === 0 && (
        <Note tone="warn">
          <Trans>
            {seriesTitle} has no {lowerLabel}. Refresh the series so the chapter exists, then import this
            archive.
          </Trans>
        </Note>
      )}

      {importable && (
        <Stack gap="sm">
          <Note tone="info">
            <Trans>
              No other file backs {lowerLabel}. Nothing has to be compared: importing adopts this archive and
              links it to the chapter.
            </Trans>
          </Note>
          <Group gap="xs">
            <Button
              leftSection={<IconFileImport size={16} />}
              loading={action.isPending && action.variables?.path === '/imports'}
              onClick={() => action.mutate({ path: '/imports', body: { fileIds: [file.id] } })}
            >
              <Trans>Import this archive</Trans>
            </Button>
            <Button component={Link} to="/import" variant="default">
              <Trans>Import page</Trans>
            </Button>
          </Group>
          <Text size="xs" c="var(--ink-4)">
            <Trans>
              Import runs the ordinary rescan on {seriesTitle}, so any other new archive in that folder is
              adopted at the same time.
            </Trans>
          </Text>
        </Stack>
      )}

      {counterparts.length > 0 && (
        <Stack gap="md">
          <Note tone="warn">
            <Trans>
              {label} already has a file. Compare the two before deciding: importing this archive links it
              alongside the existing one, it does not replace it. To swap them, delete the file you do not want
              first.
            </Trans>
          </Note>
          {counterparts.map((counterpart) => (
            <CompareArchives
              key={counterpart.chapterFileId}
              file={file}
              analysis={analysis}
              counterpart={counterpart}
              openFile={openFile}
            />
          ))}
        </Stack>
      )}
    </Panel>
  )
}

/** This archive against the one already linked, same rows, plus a page-by-page flip through both. */
function CompareArchives({
  file,
  analysis,
  counterpart,
  openFile,
}: {
  file: HealthFile
  analysis: Analysis
  counterpart: MatchCounterpart
  openFile: (id: number) => void
}) {
  const { t } = useLingui()
  const [page, setPage] = useState(1)
  const pages = Math.max(analysis.pages.length, counterpart.pages)
  // Page previews are served per inventoried archive and verified against its recorded hash, so a
  // rival file that was never scanned can be described but not shown.
  const comparable = counterpart.healthFileId != null && counterpart.version != null && pages > 0

  const height = analysis.pages.reduce((sum, p) => sum + p.height, 0)
  // Two releases of the same long-strip chapter agree on how tall the strip is and disagree on how
  // many slices it was cut into, so a page-count mismatch alone means nothing there.
  const strip = analysis.pages.some((p) => p.height > p.width * 2)
  const heights = height > 0 && counterpart.pixelHeight > 0
  const drift = heights ? Math.abs(height - counterpart.pixelHeight) / Math.max(height, counterpart.pixelHeight) : 1
  const driftPercent = Math.round(drift * 100)

  // `id` is what React keys off. The label beside it is translated, and a language switch would
  // otherwise change every key and remount the whole table.
  const rows: { id: string; label: string; mine: string; theirs: string }[] = [
    { id: 'path', label: t`Path`, mine: file.relativePath, theirs: counterpart.relativePath },
    {
      id: 'size',
      label: t`Size`,
      mine: bytes(file.size, t`Missing`),
      theirs: bytes(counterpart.size, t`Missing`),
    },
    {
      id: 'pages',
      label: t`Pages`,
      mine: String(analysis.pages.length),
      theirs: counterpart.healthFileId == null ? t`Not scanned` : String(counterpart.pages),
    },
    {
      id: 'height',
      label: t`Stacked height`,
      mine: height > 0 ? `${formatNumber(height)} px` : t`Unknown`,
      theirs: counterpart.pixelHeight > 0 ? `${formatNumber(counterpart.pixelHeight)} px` : t`Unknown`,
    },
    { id: 'analysis', label: t`Analysis`, mine: analysis.status, theirs: counterpart.status ?? t`Not scanned` },
    { id: 'source', label: t`Source`, mine: t`Not imported`, theirs: counterpart.sourceName || t`Unknown` },
    {
      id: 'hash',
      label: 'SHA-256',
      mine: file.contentHash?.slice(0, 16) ?? t`Unavailable`,
      theirs: counterpart.contentHash?.slice(0, 16) ?? t`Unavailable`,
    },
  ]

  return (
    <Panel p="md">
      <div className="health-compare">
        <div />
        <Text size="xs" fw={600} c="var(--ink-4)">
          <Trans>This archive</Trans>
        </Text>
        <Text size="xs" fw={600} c="var(--ink-4)">
          <Trans>Linked file</Trans>
        </Text>
        {rows.map(({ id, label, mine, theirs }) => (
          <Fragment key={id}>
            <Text size="xs" c="var(--ink-4)">
              {label}
            </Text>
            <Text size="sm" c="var(--ink-2)" style={{ overflowWrap: 'anywhere' }}>
              {mine}
            </Text>
            <Text size="sm" c="var(--ink-2)" style={{ overflowWrap: 'anywhere' }}>
              {theirs}
            </Text>
          </Fragment>
        ))}
      </div>

      {counterpart.contentHash != null && counterpart.contentHash === file.contentHash && (
        <Note tone="warn" mt>
          <Trans>Byte-identical to the linked file. Importing gains nothing; delete one of them.</Trans>
        </Note>
      )}

      {strip && analysis.pages.length !== counterpart.pages && (
        <Note tone="neutral" mt>
          {heights ? (
            drift <= 0.02 ? (
              <Trans>
                These are long-strip pages and the two releases cut them at different points, so page {page} on
                the left is not page {page} on the right. Stacked height is the comparable number: the two are
                within 2% of each other, so they almost certainly hold the same content.
              </Trans>
            ) : (
              <Trans>
                These are long-strip pages and the two releases cut them at different points, so page {page} on
                the left is not page {page} on the right. Stacked height is the comparable number: they differ
                by {driftPercent}%, so one of them is missing or gaining content.
              </Trans>
            )
          ) : (
            <Trans>
              These are long-strip pages and the two releases cut them at different points, so page {page} on
              the left is not page {page} on the right. Stacked height is the comparable number: one of them
              has not been scanned, so it cannot be measured yet.
            </Trans>
          )}
        </Note>
      )}

      {comparable ? (
        <>
          <SimpleGrid cols={{ base: 1, sm: 2 }} mt="md">
            {[
              { id: file.id, version: file.version, total: analysis.pages.length, alt: t`This archive` },
              {
                id: counterpart.healthFileId!,
                version: counterpart.version!,
                total: counterpart.pages,
                alt: t`Linked file`,
              },
            ].map((side) => {
              const { id: sideId, version: sideVersion, total, alt } = side
              return page <= total ? (
                <Image
                  key={sideId}
                  src={`/api/v1/health/files/${sideId}/pages/${page - 1}?version=${sideVersion}`}
                  alt={t`${alt}, page ${page}`}
                  h={300}
                  fit="contain"
                  className="health-page-preview"
                />
              ) : (
                <Text key={sideId} size="sm" c="var(--ink-4)" ta="center">
                  <Trans>
                    {alt} has no page {page}
                  </Trans>
                </Text>
              )
            })}
          </SimpleGrid>
          <Group justify="space-between" mt="md">
            <Pagination value={page} onChange={setPage} total={pages} siblings={1} size="sm" />
            {counterpart.healthFileId != null && (
              <Button size="xs" variant="subtle" onClick={() => openFile(counterpart.healthFileId!)}>
                <Trans>Review linked file</Trans>
              </Button>
            )}
          </Group>
        </>
      ) : (
        <Note tone="neutral" mt>
          <Trans>
            The linked file has not been inventoried yet, so its pages cannot be shown. Run Scan files, then
            come back to compare them.
          </Trans>
        </Note>
      )}
    </Panel>
  )
}

/** The most rows HealthController serves for one group. */
const GROUP_ROWS_MAX = 500

/**
 * Operations of one kind that ended the same way, grouped by the server so the count is the whole
 * group, not what fits on a page. A bulk delete the filesystem refused reads as the single
 * problem it is. The newest rows come with the group; Show all loads the rest.
 */
function OperationGroup({ group, onReview }: { group: OperationGroupData; onReview: (id: number) => void }) {
  const [expanded, setExpanded] = useState(false)
  const all = useHealthData<{ items: HealthOperation[]; total: number }>(
    `/operations/group?key=${encodeURIComponent(group.key)}&take=${Math.min(group.count, GROUP_ROWS_MAX)}`,
    expanded,
  )
  const dismiss = useHealthAction()
  const count = group.count
  const max = GROUP_ROWS_MAX
  const shown = expanded && all.data ? all.data.items : group.rows
  const finished = FINISHED_STATES.includes(group.status)
  return (
    <Panel p={0} className="health-op-group">
      <div className="health-op-head">
        <Group justify="space-between" wrap="nowrap">
          <Group gap="sm">
            <Text fw={600}>
              {group.kind === 'delete' ? (
                count === 1 ? (
                  <Trans>Deletion</Trans>
                ) : (
                  <Plural value={count} one="# deletion" other="# deletions" />
                )
              ) : count === 1 ? (
                <Trans>Replacement</Trans>
              ) : (
                <Plural value={count} one="# replacement" other="# replacements" />
              )}
            </Text>
            <Status value={group.status} />
          </Group>
          {finished && (
            <Button
              size="compact-sm"
              variant="subtle"
              color="var(--neutral)"
              loading={dismiss.isPending}
              onClick={() => dismiss.mutate({ path: '/operations/group/dismiss', body: { key: group.key } })}
            >
              {count === 1 ? <Trans>Dismiss</Trans> : <Trans>Dismiss all</Trans>}
            </Button>
          )}
        </Group>
        {group.error && (
          <Text size="sm" c="var(--ink-3)">
            {group.error}
          </Text>
        )}
        {dismiss.error && (
          <Text size="sm" c="var(--danger)">
            {dismiss.error.message}
          </Text>
        )}
      </div>
      <ul className="health-op-rows">
        {shown.map((op) => {
          const fileName = op.relativePath?.split('/').pop() ?? null
          return (
            <li key={op.id} className="health-op-row">
              <SeriesLine
                seriesId={op.seriesId}
                title={op.seriesTitle ?? fileName ?? `#${op.fileId}`}
                coverUrl={op.coverUrl ?? null}
                meta={[
                  op.seriesTitle && fileName && op.relativePath ? (
                    <MonoValue key="file" value={fileName} full={op.relativePath} focusable={false} fz="var(--type-meta)" c="var(--ink-3)" />
                  ) : null,
                ]}
              />
              <Text size="xs" c="var(--ink-3)" className="health-op-when">
                <TimeAgo value={op.createdAt} />
              </Text>
              <Button size="compact-sm" variant="default" onClick={() => onReview(op.id)}>
                {op.status === 'review' ? <Trans>Review</Trans> : <Trans>Details</Trans>}
              </Button>
            </li>
          )
        })}
      </ul>
      {count > group.rows.length && (
        <div className="health-op-more">
          <Button size="compact-sm" variant="subtle" color="var(--neutral)" onClick={() => setExpanded((e) => !e)}>
            {expanded ? (
              <Trans>Show fewer</Trans>
            ) : count > GROUP_ROWS_MAX ? (
              <Trans>
                Show newest {max} of {count}
              </Trans>
            ) : (
              <Plural value={count} one="Show all # operation" other="Show all # operations" />
            )}
          </Button>
          {expanded && all.isFetching && !all.data && <Skeleton h={10} w={56} ml="sm" display="inline-block" aria-hidden />}
          {expanded && all.error && (
            <Text size="sm" c="var(--danger)" mt="xs">
              {all.error.message}
            </Text>
          )}
        </div>
      )}
    </Panel>
  )
}

function OperationReview({ id, close, open }: { id: number; close: () => void; open: (id: number) => void }) {
  const { t } = useLingui()
  const { data, error } = useHealthData<OperationDetail>(`/operations/${id}`, true, (detail) =>
    detail && RUNNING_STATES.includes(detail.operation.status) ? 3000 : false,
  )
  const action = useHealthAction()
  const [confirm, setConfirm] = useState(false)
  const [reset, setReset] = useState(false)
  const chaptersCount = data?.chapters.length ?? 0
  const finished = !!data && FINISHED_STATES.includes(data.operation.status)
  const chapterLabel =
    (data && chapterSpan(data.chapters)) ?? plural(chaptersCount, { one: '# chapter', other: '# chapters' })
  const relinkPath = data?.relinkTo?.relativePath ?? ''

  return (
    <Modal
      opened
      onClose={close}
      title={<ModalHeading title={finished ? t`Operation details` : t`Review operation`} />}
      size={MODAL_SIZE.xwide}
      phone="full"
    >
      <Stack gap="lg">
        {(error ?? action.error) && <Note tone="danger" role="alert">{(error ?? action.error)?.message}</Note>}
        {!data ? (
          <ReviewSkeleton />
        ) : (
          <div className="health-review">
            <div className="health-review-column">
              {data.operation.error && <Note tone="danger" role="alert">{data.operation.error}</Note>}
              {finished ? (
                <OperationOutcome detail={data} />
              ) : data.operation.kind === 'delete' ? (
                <Note
                  tone={data.file.size < 0 || data.relinkTo || chaptersCount === 0 ? 'warn' : 'danger'}
                  role={data.file.size < 0 || data.relinkTo || chaptersCount === 0 ? undefined : 'alert'}
                >
                  {data.file.size < 0 ? (
                    <Trans>
                      This file is already gone from disk, so nothing is deleted. It drops the record that
                      still links these chapters to it, so they stop reading as downloaded.
                    </Trans>
                  ) : data.relinkTo ? (
                    plural(chaptersCount, {
                      one: `This permanently deletes the archive. ${chapterLabel} then reads from the identical copy at ${relinkPath}, so nothing becomes unavailable.`,
                      other: `This permanently deletes the archive. ${chapterLabel} then read from the identical copy at ${relinkPath}, so nothing becomes unavailable.`,
                    })
                  ) : chaptersCount > 0 ? (
                    plural(chaptersCount, {
                      one: `This permanently deletes the archive, and ${chapterLabel} reads from it. It will show as not downloaded. Chapter records and reading history remain.`,
                      other: `This permanently deletes the archive, and ${chapterLabel} read from it. They will show as not downloaded. Chapter records and reading history remain.`,
                    })
                  ) : (
                    <Trans>This permanently deletes the archive. No chapter reads from it.</Trans>
                  )}{' '}
                  {!data.relinkTo && data.chapters.some((c) => c.wanted) && (
                    <Trans>Wanted chapters may be downloaded again by existing automation.</Trans>
                  )}
                </Note>
              ) : (
                <>
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>Review every candidate before applying. Originals remain unchanged until approval.</Trans>
                  </Text>
                  {data.candidates.map((candidate) => {
                    const chapter = data.chapters.find((c) => c.id === candidate.chapterId)
                    const chapterName = (chapter && (chapterSpan([chapter]) ?? chapter.title)) || t`Chapter`
                    const pageCount = candidate.analysis.pages.length
                    return (
                      <Panel key={candidate.chapterId} p="md">
                        <Group justify="space-between" wrap="nowrap" className="panel-title-row">
                          <PanelTitle>
                            <Trans>
                              {chapterName}: <Plural value={pageCount} one="# page" other="# pages" />
                            </Trans>
                          </PanelTitle>
                          <Status value={candidate.analysis.status} />
                        </Group>
                        {candidate.analysis.problems.map((p, i) => (
                          <Text key={i} c={color(p.severity)} size="sm">
                            {p.message}
                          </Text>
                        ))}
                        <SimpleGrid cols={{ base: 1, sm: 2 }}>
                          {candidate.analysis.pages.slice(0, 4).map((p, index) => {
                            const pageNumber = index + 1
                            return (
                              <Image
                                key={p.name}
                                h={200}
                                fit="contain"
                                className="health-page-preview"
                                src={`/api/v1/health/operations/${id}/candidates/${candidate.chapterId}/pages/${index}`}
                                alt={t`Candidate page ${pageNumber}`}
                              />
                            )
                          })}
                        </SimpleGrid>
                      </Panel>
                    )
                  })}
                </>
              )}
            </div>

            <div className="health-review-column">
              <Panel p="md">
                <Status value={data.operation.status} />
                <Text size="xs" c="var(--ink-3)" mt="xs" component="div">
                  <Trans>Operation</Trans> <MonoValue value={String(id)} copy />
                </Text>
                <Text fw={600} mt="sm" component="div">
                  <MonoValue value={data.file.relativePath} copy />
                </Text>
                <Text component="div" size="sm" c="var(--ink-3)" mt={4}>
                  <MetaList
                    items={[
                      bytes(data.file.size, t`Missing`),
                      <Plural key="chapters" value={chaptersCount} one="# affected chapter" other="# affected chapters" />,
                    ]}
                  />
                </Text>
              </Panel>

              {!finished && (data.operation.status === 'review' || (data.operation.kind === 'repair' && data.requiresReset)) && (
                <Panel p="md">
                  <Stack gap="sm">
                    {data.operation.kind === 'repair' && data.requiresReset && (
                      <Checkbox
                        checked={reset}
                        onChange={(e) => setReset(e.currentTarget.checked)}
                        label={t`Reset bookmarks and resume positions for affected chapters across all users. Completed status and reading history are preserved.`}
                      />
                    )}
                    {data.operation.status === 'review' && (
                      <Checkbox
                        checked={confirm}
                        onChange={(e) => setConfirm(e.currentTarget.checked)}
                        label={
                          data.operation.kind !== 'delete'
                            ? t`I approve applying these replacement files.`
                            : data.file.size < 0
                              ? t`I confirm removing the file links for this missing archive.`
                              : t`I confirm permanent deletion of this archive and all its file links.`
                        }
                      />
                    )}
                  </Stack>
                </Panel>
              )}
            </div>
          </div>
        )}
      </Stack>
      {data && (
        <ModalFooter
          status={<Plural value={chaptersCount} one="# affected chapter" other="# affected chapters" />}
        >
          {finished ? (
            <>
              <Button
                variant="default"
                loading={action.isPending && action.variables?.path.endsWith('/dismiss')}
                onClick={() => action.mutate({ path: `/operations/${id}/dismiss` }, { onSuccess: close })}
              >
                <Trans>Dismiss</Trans>
              </Button>
              {data.retryable && (
                <Button
                  loading={action.isPending && action.variables?.path.endsWith('/retry')}
                  onClick={() =>
                    action.mutate({ path: `/operations/${id}/retry` }, { onSuccess: (next) => open(next.id) })
                  }
                >
                  <Trans>Retry</Trans>
                </Button>
              )}
            </>
          ) : (
            <>
              <Button
                variant="default"
                onClick={() => action.mutate({ path: `/operations/${id}/cancel` }, { onSuccess: close })}
              >
                <Trans>Cancel operation</Trans>
              </Button>
              {data.operation.status === 'review' && (
                <Button
                  color={data.operation.kind === 'delete' ? 'var(--danger-fill)' : undefined}
                  loading={action.isPending && action.variables?.path.endsWith('/apply')}
                  disabled={!confirm || (data.operation.kind === 'repair' && data.requiresReset && !reset)}
                  onClick={() =>
                    action.mutate(
                      {
                        path: `/operations/${id}/apply`,
                        body: { version: data.operation.version, confirmed: confirm, resetPositions: reset },
                      },
                      { onSuccess: close },
                    )
                  }
                >
                  {data.operation.kind !== 'delete' ? (
                    <Trans>Apply replacement</Trans>
                  ) : data.file.size < 0 ? (
                    <Trans>Remove the record</Trans>
                  ) : (
                    <Trans>Permanently delete</Trans>
                  )}
                </Button>
              )}
            </>
          )}
        </ModalFooter>
      )}
    </Modal>
  )
}

/** What a finished operation did, in place of the review it no longer needs. */
function OperationOutcome({ detail }: { detail: OperationDetail }) {
  const { operation, file, retryable } = detail
  const requested = formatDateTime(operation.createdAt)
  const finishedAt = operation.finishedAt ? formatDateTime(operation.finishedAt) : null
  return (
    <Stack gap="xs">
      <Text>
        {operation.status === 'completed' ? (
          operation.kind !== 'delete' ? (
            <Trans>The replacement was applied.</Trans>
          ) : file.size < 0 ? (
            <Trans>The record of the missing archive was removed.</Trans>
          ) : (
            <Trans>The archive was deleted.</Trans>
          )
        ) : operation.status === 'cancelled' ? (
          <Trans>Cancelled. Nothing in the library was changed.</Trans>
        ) : (
          <Trans>Nothing in the library was changed.</Trans>
        )}
      </Text>
      {operation.status === 'failed' && (
        <Text size="sm" c="var(--ink-3)">
          {retryable ? (
            <Trans>The file has not changed since, so you can run this again.</Trans>
          ) : (
            <Trans>The file has changed or is gone since, so this cannot run again.</Trans>
          )}
        </Text>
      )}
      <Text size="sm" c="var(--ink-3)">
        {finishedAt ? (
          <Trans>
            Requested {requested}, finished {finishedAt}
          </Trans>
        ) : (
          <Trans>Requested {requested}</Trans>
        )}
      </Text>
    </Stack>
  )
}

const BULK_LABEL: Record<string, MessageDescriptor> = {
  refresh: msg`Refreshing series`,
  rescan: msg`Rescanning series files`,
  refreshMetadata: msg`Refreshing series metadata`,
  searchMissing: msg`Searching for missing chapters`,
  rename: msg`Renaming series`,
  move: msg`Moving series`,
}

/** Where a row's behaviour is set, when there is one place for it. */
const RUNNING_LINK: Partial<Record<RunningItem['kind'], string>> = {
  enhance: '/settings?tab=library&s=upscaling',
  prepareAhead: '/settings?tab=library&s=upscaling',
  pageConversion: '/settings?tab=library&s=page-conversion',
  watermarkScan: '/settings?tab=library&s=watermarks',
  downloads: '/activity',
}

function RunningRow({ item }: { item: RunningItem }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const active = item.active ?? 0
  const waiting = item.waiting ?? 0
  const done = item.done ?? 0

  let title: ReactNode
  const facts: ReactNode[] = []
  switch (item.kind) {
    case 'job':
      title = item.label
      if (item.total) {
        const doneText = formatNumber(done)
        const totalText = formatNumber(item.total)
        facts.push(<Trans key="progress">{doneText} of {totalText}</Trans>)
      }
      break
    case 'enhance':
      title = t`Enhancing pages for readers`
      if (active > 0) facts.push(<Plural key="active" value={active} one="# page in progress" other="# pages in progress" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# page waiting" other="# pages waiting" />)
      break
    case 'prepareAhead':
      title = t`Preparing chapters ahead`
      if (active > 0) facts.push(<Plural key="active" value={active} one="# page in progress" other="# pages in progress" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# page left" other="# pages left" />)
      break
    case 'pageConversion':
      title = t`Converting pages`
      if (item.done != null)
        facts.push(<Plural key="done" value={done} one="# file done this pass" other="# files done this pass" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# file left" other="# files left" />)
      break
    case 'creditScan':
      title = t`Finding credit pages`
      if (done > 0) facts.push(<Plural key="done" value={done} one="# chapter searched" other="# chapters searched" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# chapter left" other="# chapters left" />)
      if (item.control === 'resume') facts.push(<Trans key="paused">Paused</Trans>)
      break
    case 'watermarkScan': {
      title = t`Finding watermarks`
      const doneText = formatNumber(done)
      facts.push(
        <Trans key="progress">
          {doneText} of <Plural value={item.total ?? 0} one="# file searched" other="# files searched" />
        </Trans>,
      )
      if (item.phase === 'learning') facts.push(<Trans key="phase">Learning the series' stamp</Trans>)
      if (item.phase === 'holding') facts.push(<Trans key="phase">Waiting while pages are read or enhanced</Trans>)
      break
    }
    case 'downloads':
      title = t`Downloading chapters`
      facts.push(<Plural key="active" value={active} one="# in progress" other="# in progress" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# queued" other="# queued" />)
      break
    case 'sourceMatch':
      title = t`Matching series to their sources`
      facts.push(<Plural key="active" value={active} one="# series" other="# series" />)
      break
    case 'bulk': {
      const label = item.detail ? BULK_LABEL[item.detail] : undefined
      title = label ? renderLabel(label) : t`Bulk series edit`
      if (item.total) {
        const doneText = formatNumber(done)
        const totalText = formatNumber(item.total)
        facts.push(<Trans key="progress">{doneText} of {totalText} series</Trans>)
      }
      break
    }
  }
  if (item.startedAtUtc) {
    // One span, so the MetaList item's flex layout keeps the space before the time.
    facts.push(
      <span key="started">
        <Trans>
          Started <TimeAgo value={item.startedAtUtc} />
        </Trans>
      </span>,
    )
  }
  const link = RUNNING_LINK[item.kind]

  return (
    <div className="health-running-row">
      <StatusDot tone="info" live />
      <div style={{ minWidth: 0 }}>
        <Text size="sm" c="var(--ink-hi)" fw={600}>
          {title}
        </Text>
        {(item.kind === 'pageConversion' || item.kind === 'creditScan' || item.kind === 'watermarkScan') && item.detail && (
          <Text size="xs" c="var(--ink-3)" mt={2} truncate="start" title={item.detail}>
            {item.detail}
          </Text>
        )}
        {facts.length > 0 && (
          <Text component="div" size="xs" c="var(--ink-3)" mt={2} className="tnum">
            <MetaList items={facts} />
          </Text>
        )}
      </div>
      <Group gap={4} className="health-running-actions">
        {link && (
          <Button component={Link} to={link} size="compact-xs" variant="subtle" color="var(--ink-3)">
            {item.kind === 'downloads' ? <Trans>Open activity</Trans> : <Trans>Settings</Trans>}
          </Button>
        )}
        {item.control && <RunningControl item={item} />}
      </Group>
    </div>
  )
}

/**
 * Stop for a job or a bulk edit, pause for the conversion pass or the download queue. A stopped job
 * ends at its next check and runs again on its own schedule, so the row stays until the poll drops it.
 */
function RunningControl({ item }: { item: RunningItem }) {
  const { t } = useLingui()
  const jobLabel = item.label
  const qc = useQueryClient()
  const stop = useHealthAction()
  const pauseConversion = usePausePageConversion()
  const pauseQueue = usePauseQueue()
  const resumeQueue = useResumeQueue()
  const [stopping, setStopping] = useState(false)
  const settled = {
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['health-workspace', '/running'] }),
    onError: (error: Error) => notifications.show({ color: 'var(--danger)', message: error.message }),
  }

  if (item.control === 'stop' && item.stopId) {
    const path = item.kind === 'bulk' ? `/running/bulk/${item.stopId}/stop` : `/running/jobs/${encodeURIComponent(item.stopId)}/stop`
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerStop size={16} />}
        loading={stop.isPending}
        disabled={stopping}
        aria-label={jobLabel ? (stopping ? t`Stopping ${jobLabel}` : t`Stop ${jobLabel}`) : undefined}
        onClick={() =>
          stop.mutate(
            { path },
            {
              ...settled,
              onSuccess: () => {
                setStopping(true)
                settled.onSuccess()
              },
            },
          )
        }
      >
        {stopping ? <Trans>Stopping</Trans> : <Trans>Stop</Trans>}
      </Button>
    )
  }
  if (item.control === 'pause' && item.kind === 'pageConversion') {
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerPause size={16} />}
        loading={pauseConversion.isPending}
        onClick={() => pauseConversion.mutate(undefined, settled)}
      >
        <Trans>Pause pass</Trans>
      </Button>
    )
  }
  if (item.kind === 'creditScan' && (item.control === 'pause' || item.control === 'resume')) {
    const pausing = item.control === 'pause'
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={pausing ? <IconPlayerPause size={16} /> : <IconPlayerPlay size={16} />}
        loading={stop.isPending}
        onClick={() => stop.mutate({ path: `/running/creditscan/${pausing ? 'pause' : 'resume'}` }, settled)}
      >
        {pausing ? <Trans>Pause</Trans> : <Trans>Resume</Trans>}
      </Button>
    )
  }
  if (item.kind === 'downloads' && item.control === 'pause') {
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerPause size={16} />}
        loading={pauseQueue.isPending}
        onClick={() => pauseQueue.mutate({}, settled)}
      >
        <Trans>Pause downloads</Trans>
      </Button>
    )
  }
  if (item.kind === 'downloads' && item.control === 'resume') {
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerPlay size={16} />}
        loading={resumeQueue.isPending}
        onClick={() => resumeQueue.mutate(undefined, settled)}
      >
        <Trans>Resume downloads</Trans>
      </Button>
    )
  }
  return null
}

/**
 * What Maki is busy with right now, so a busy processor or a large memory figure has a name.
 * Polls quickly while something runs so the counts move, and slower when idle. `compact` puts an idle
 * server on one line, for a phone.
 */
function RunningPanel({ compact }: { compact: boolean }) {
  const { t } = useLingui()
  const running = useHealthData<RunningWork>('/running', true, (data) => (data?.items.length ? 3000 : 10_000))
  const items = running.data?.items ?? []
  const process = running.data?.process
  const cores = process?.cores ?? 0
  const facts: [string, ReactNode, ReactNode][] = [
    [
      t`Processor`,
      process && formatPercent(process.cpuPercent / 100),
      process && <Plural key="cores" value={cores} one="of # core" other="of # cores" />,
    ],
    [t`Memory`, process && formatBytes(process.memoryBytes), null],
    [t`Tasks`, process && formatNumber(items.length), null],
  ]

  if (compact && items.length === 0 && !running.error) {
    return (
      <Panel className="health-running-idle" px="md" py="sm">
        <IconActivity size={18} aria-hidden />
        <Text component="h2" size="sm" fw={600}>
          <Trans>Running now</Trans>
        </Text>
        <Text component="div" size="xs" c="var(--ink-3)" className="tnum">
          {process ? (
            <MetaList
              items={[
                <Fragment key="cpu">
                  {facts[0][1]} {facts[0][2]}
                </Fragment>,
                facts[1][1],
              ]}
            />
          ) : (
            <Skeleton h={14} w={128} />
          )}
        </Text>
      </Panel>
    )
  }

  return (
    <Stack gap="sm">
      <SectionHeader icon={IconActivity} title={t`Running now`} count={items.length > 0 ? items.length : undefined} />
      <Panel p="lg">
        <div className="health-facts">
          {facts.map(([label, fact, hint]) => (
            <div key={label}>
              <Text size="xs" c="var(--ink-4)">
                {label}
              </Text>
              {fact ? (
                <Text size="sm" c="var(--ink-2)" fw={600} className={hint ? 'tnum' : undefined} mt={2}>
                  {fact}
                  {hint && (
                    <Text span size="xs" c="var(--ink-4)" fw={400} ml={6}>
                      {hint}
                    </Text>
                  )}
                </Text>
              ) : (
                <Skeleton h={20} w={64} mt={2} />
              )}
            </div>
          ))}
        </div>
        {running.error ? (
          <Note tone="danger" role="alert" mt>
            {running.error.message}
          </Note>
        ) : items.length === 0 ? null : (
          <div className="health-running-list">
            {items.map((item, i) => (
              <RunningRow key={item.stopId ?? `${item.kind}-${item.label ?? item.detail ?? ''}-${i}`} item={item} />
            ))}
          </div>
        )}
      </Panel>
    </Stack>
  )
}

/** Jobs repeating this often are housekeeping ticks; they stay out of the short list. */
const FREQUENT_SECONDS = 5 * 60
/** How many upcoming jobs the short list shows. */
const SCHEDULED_SHORT = 8

function RepeatLabel({ seconds }: { seconds: number }) {
  if (seconds % 86_400 === 0) {
    const days = seconds / 86_400
    return <Plural value={days} one="Every day" other="Every # days" />
  }
  if (seconds % 3600 === 0) {
    const hours = seconds / 3600
    return <Plural value={hours} one="Every hour" other="Every # hours" />
  }
  if (seconds % 60 === 0) {
    const minutes = seconds / 60
    return <Plural value={minutes} one="Every minute" other="Every # minutes" />
  }
  return <Plural value={seconds} one="Every second" other="Every # seconds" />
}

function NextRun({ at }: { at: string }) {
  const { t } = useLingui()
  const soon = new Date(at).getTime() - Date.now() < 60_000
  return (
    <Tooltip label={formatDateTime(at)}>
      <span>{soon ? t`in under a minute` : relativeTime(at, 'narrow')}</span>
    </Tooltip>
  )
}

/** Run now, behind a short confirmation for a job that keeps the processor busy for an hour or more. */
function RunNowButton({
  label,
  heavy,
  loading,
  disabled,
  onRun,
}: {
  label: string
  heavy: boolean
  loading: boolean
  disabled: boolean
  onRun: () => void
}) {
  const { t } = useLingui()
  const [asking, setAsking] = useState(false)
  const button = (
    <Button
      size="compact-xs"
      variant="default"
      leftSection={<IconPlayerPlay size={16} />}
      loading={loading}
      disabled={disabled}
      onClick={heavy ? () => setAsking((v) => !v) : onRun}
      aria-label={t`Run now: ${label}`}
      aria-expanded={heavy ? asking : undefined}
    >
      <Trans>Run now</Trans>
    </Button>
  )
  if (!heavy) return button
  return (
    <Popover opened={asking} onChange={setAsking} position="bottom-end" withArrow width={280}>
      <Popover.Target>{button}</Popover.Target>
      <Popover.Dropdown>
        <Text size="sm">
          <Trans>This builds the search index on this server and can keep the processor busy for an hour or more.</Trans>
        </Text>
        <Group justify="flex-end" gap="xs" mt="sm">
          <Button size="xs" variant="default" onClick={() => setAsking(false)}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            size="xs"
            onClick={() => {
              setAsking(false)
              onRun()
            }}
          >
            <Trans>Start building</Trans>
          </Button>
        </Group>
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * Every Quartz job with its last and next run, and a way to start one now. A job that checks its own
 * hour or switch can still find nothing to do when started by hand.
 */
function ScheduledPanel() {
  const { t } = useLingui()
  const scheduled = useHealthData<ScheduledJob[]>('/scheduled', true, 15_000)
  const run = useHealthAction()
  const [showAll, setShowAll] = useState(false)
  const jobs = scheduled.data ?? []
  const frequent = (job: ScheduledJob) => job.intervalSeconds != null && job.intervalSeconds <= FREQUENT_SECONDS
  const sorted = [...jobs].sort(
    (a, b) =>
      Number(b.running) - Number(a.running) ||
      (a.nextRunUtc ?? '￿').localeCompare(b.nextRunUtc ?? '￿') ||
      a.label.localeCompare(b.label),
  )
  const short = sorted.filter((job) => job.running || !frequent(job)).slice(0, SCHEDULED_SHORT)
  const shown = showAll ? sorted : short
  const total = jobs.length
  const pendingKey = run.isPending ? run.variables?.path : undefined

  const start = (job: ScheduledJob) => {
    const label = job.label
    run.mutate(
      { path: `/scheduled/${encodeURIComponent(job.group)}/${encodeURIComponent(job.name)}/run` },
      {
        onSuccess: () => {
          // useHealthAction already refetches everything under 'health-workspace', running and scheduled included.
          notifications.show({ color: 'var(--ok)', message: t`Started ${label}` })
        },
        onError: (error) => notifications.show({ color: 'var(--danger)', message: error.message }),
      },
    )
  }

  return (
    <Stack gap="sm">
      <SectionHeader
        icon={IconClock}
        title={t`Scheduled jobs`}
        count={jobs.length > 0 ? jobs.length : undefined}
        action={
          total > short.length && (
            <Button
              size="compact-sm"
              variant="subtle"
              color="var(--ink-3)"
              aria-expanded={showAll}
              aria-label={showAll ? undefined : plural(total, { one: 'Show all # job', other: 'Show all # jobs' })}
              onClick={() => setShowAll((v) => !v)}
            >
              {/* The count sits beside the title, so the visible label does not repeat it and the title keeps its line on a phone. */}
              {showAll ? <Trans>Show fewer</Trans> : <Trans>Show all</Trans>}
            </Button>
          )
        }
      />
      {scheduled.error ? (
        <Note tone="danger" role="alert">{scheduled.error.message}</Note>
      ) : scheduled.isPending ? (
        <TableSkeleton columns={5} rows={6} />
      ) : (
        <Panel p={0} className="table-panel">
          <Table.ScrollContainer minWidth={760}>
            <Table className="panel-table table-stack health-jobs-table" layout="fixed">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>
                    <Trans>Job</Trans>
                  </Table.Th>
                  <Table.Th w={170}>
                    <Trans>Repeats</Trans>
                  </Table.Th>
                  <Table.Th w={140}>
                    <Trans>Last run</Trans>
                  </Table.Th>
                  <Table.Th w={160}>
                    <Trans>Next run</Trans>
                  </Table.Th>
                  <Table.Th w={124}>
                    <VisuallyHidden>
                      <Trans>Actions</Trans>
                    </VisuallyHidden>
                  </Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {shown.map((job) => {
                  const path = `/scheduled/${encodeURIComponent(job.group)}/${encodeURIComponent(job.name)}/run`
                  return (
                    <Table.Tr key={`${job.group}.${job.name}`}>
                      <Table.Td data-stack="lead">
                        <Text size="sm" c="var(--ink-hi)" fw={600} truncate>
                          {job.label}
                        </Text>
                      </Table.Td>
                      <Table.Td>
                        <Text size="sm" c="var(--ink-3)" truncate>
                          {job.intervalSeconds ? <RepeatLabel seconds={job.intervalSeconds} /> : <Trans>On demand</Trans>}
                        </Text>
                      </Table.Td>
                      <Table.Td data-label={t`Last run`}>
                        <Text size="sm" c={job.lastFailed ? 'var(--danger)' : 'var(--ink-3)'} truncate>
                          {job.lastRunUtc ? (
                            <TimeAgo
                              value={job.lastRunUtc}
                              tip={job.lastFailed ? t`Failed at ${formatDateTime(job.lastRunUtc)}` : undefined}
                            />
                          ) : (
                            <Trans>Not yet</Trans>
                          )}
                        </Text>
                      </Table.Td>
                      <Table.Td data-label={job.running || job.paused || !job.nextRunUtc ? undefined : t`Next run`}>
                        <Text size="sm" c="var(--ink-3)" truncate>
                          {job.running ? (
                            <StatusDot tone="info" live>
                              <Trans>Running</Trans>
                            </StatusDot>
                          ) : job.paused ? (
                            <Trans>Paused</Trans>
                          ) : job.nextRunUtc ? (
                            <NextRun at={job.nextRunUtc} />
                          ) : (
                            '-'
                          )}
                        </Text>
                      </Table.Td>
                      <Table.Td ta="right" data-stack="end">
                        {!job.running && (
                          <RunNowButton
                            label={job.label}
                            heavy={job.heavy}
                            loading={pendingKey === path}
                            disabled={run.isPending && pendingKey !== path}
                            onRun={() => start(job)}
                          />
                        )}
                      </Table.Td>
                    </Table.Tr>
                  )
                })}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        </Panel>
      )}
    </Stack>
  )
}

function CachePanel() {
  const { t } = useLingui()
  const cache = useImageCache()
  const rebuild = useRebuildImageCache()

  return (
    <Stack gap="sm">
      <SectionHeader icon={IconPhotoScan} title={t`Image cache and backups`} />
      <Panel p="lg">
      {cache.isError && !cache.data && (
        <Box mb="md">
          <ListError
            title={t`Couldn't load the image cache size`}
            error={cache.error}
            onRetry={cache.refetch}
            retrying={cache.isFetching}
          />
        </Box>
      )}
      <Group justify="space-between" align="center" gap="lg">
        {(cache.data || cache.isPending) && (
          <div className="health-facts" aria-busy={cache.isPending || undefined}>
            {(
              [
                [t`Posters`, cache.data && bytes(cache.data.usage.coverBytes, t`Missing`)],
                [t`Thumbnails`, cache.data && bytes(cache.data.usage.thumbnailBytes, t`Missing`)],
                [t`Missing posters`, cache.data?.usage.coversMissing],
              ] as const
            ).map(([label, fact]) => (
              <div key={label}>
                <Text size="xs" c="var(--ink-4)">
                  {label}
                </Text>
                <Text size="sm" c="var(--ink-2)" fw={600} mt={2}>
                  {cache.data ? (
                    fact
                  ) : (
                    <Skeleton
                      component="span"
                      display="inline-block"
                      h={14}
                      w={56}
                      className="health-fact-skeleton"
                      style={{ verticalAlign: 'middle' }}
                    />
                  )}
                </Text>
              </div>
            ))}
          </div>
        )}
        <Group gap="xs">
          <Button
            variant="default"
            loading={rebuild.isPending || cache.data?.status.running}
            onClick={() => rebuild.mutate(false)}
          >
            <Trans>Rebuild missing images</Trans>
          </Button>
          <Button component={Link} to="/settings?tab=system" variant="default">
            <Trans>Backup and cache tools</Trans>
          </Button>
        </Group>
      </Group>
      {(cache.error ?? rebuild.error) && (
        <Note tone="danger" role="alert" mt>
          {(cache.error ?? rebuild.error)?.message}
        </Note>
      )}
      </Panel>
    </Stack>
  )
}

function refreshingLabel(done: number, total: number) {
  return (
    <Trans>
      Refreshing {done} of {total}
    </Trans>
  )
}
