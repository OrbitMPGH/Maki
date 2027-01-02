import { useCallback, useEffect, useRef, useState } from 'react'
import { useDebouncedValue } from '@mantine/hooks'
import { useQueries, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { useLocation, useSearchParams } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { IconCircleCheck, IconDownload, IconEye, IconEyeOff, IconFileImport, IconRefresh, IconScan, IconStethoscope } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { errorText } from '../../api/errorText'
import { useAutoMatchSources } from '../../api/hooks'
import {
  healthQuery,
  useHealthAction,
  useHealthData,
  useHealthFetch,
  type HealthFile,
  type HealthFilesPage,
  type SeriesFilesPage,
  type SeriesFilesRow,
  type SeriesMap,
  type SeriesMapFile,
  type UnlinkedCase,
} from '../../api/health'
import {
  addPicks,
  deleteCalls,
  mapPick,
  pickedOf,
  picksBySeries,
  planDelete,
  runDeletes,
  settledBy,
  withoutPicks,
  type DeletePlan,
  type HealthPick,
} from '../../lib/healthPicks'
import { willLeave, willReturn } from '../../lib/reflow'
import type { SelectionAction } from '../../components/ui/SelectionBar'
import { DAMAGE, FINDING_LABEL, FINDING_STATES, type DeleteReport } from './shared'
import { useClampedPage } from './useClampedPage'

/** The Files tab's state filter as the address holds it: `all`, or one state. Open when it names none. */
const stateFromAddress = (value: string | null) =>
  value === 'all' ? null : value && FINDING_STATES.includes(value) ? value : 'open'

/** The kind a link names, as Needs you sends it. */
const kindFromAddress = (value: string | null) => (value && Object.hasOwn(FINDING_LABEL, value) ? value : null)

/** One row per series, or one per file. */
export type FilesView = 'series' | 'files'

/** The file whose details are open, and the series it was opened from. */
export interface OpenFile {
  id: number
  seriesId: number | null
}

/** What the Files tab lists, beside the state and the view, which are in the address. */
interface ListedFiles {
  search: string
  root: string | null
  kind: string | null
  fileCase: UnlinkedCase | null
  page: number
  open: OpenFile | null
  /** Series whose map is open. */
  expanded: ReadonlySet<number>
}

/** What each history entry showed last, so Back finds it also from another page. One map for each running app. */
const entryLists = new WeakMap<QueryClient, Map<string, ListedFiles>>()
const entriesOf = (client: QueryClient) => {
  const entries = entryLists.get(client) ?? new Map<string, ListedFiles>()
  entryLists.set(client, entries)
  return entries
}

/** Filters whose answers for all files stand above the list: those come with the list of files. */
const ANSWERED = ['missing', 'duplicate', 'unlinked']
/** What one call takes, except deletions and replacements. */
const CALL_MAX = 500

/** What a series row can do with all its files at once. */
export type SeriesRun = 'download' | 'sources' | 'import' | 'records' | 'rescan' | 'verify' | 'acknowledged' | 'ignored' | 'delete'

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

/**
 * What the Files tab holds: its filters, page and picks, and what acts on them. The page calls it, so all of
 * it stays while another tab is open.
 */
export function useFilesTab({
  active,
  params,
  scanning,
}: {
  /** The tab is open, or about to be: it neither fetches nor polls otherwise. */
  active: boolean
  params: URLSearchParams
  scanning: boolean
}) {
  const { t } = useLingui()
  const [, setParams] = useSearchParams()
  const { key: entryKey } = useLocation()
  const queryClient = useQueryClient()
  const entries = entriesOf(queryClient)
  const [left] = useState(() => entries.get(entryKey))
  const [search, setSearch] = useState(left?.search ?? '')
  const [root, setRoot] = useState(left?.root ?? null)
  const kindLink = kindFromAddress(params.get('kind'))
  const [kind, setKind] = useState(left ? left.kind : kindLink)
  // Under the Unlinked filter, one case of it.
  const [fileCase, setFileCase] = useState(left?.fileCase ?? null)
  const state = stateFromAddress(params.get('state'))
  const view: FilesView = params.get('view') === 'files' ? 'files' : 'series'
  const [page, setPage] = useState(left?.page ?? 1)
  const fileLink = Number(params.get('file')) || null
  const [open, setOpen] = useState<OpenFile | null>(left ? left.open : fileLink ? { id: fileLink, seriesId: null } : null)
  const [expanded, setExpanded] = useState<ReadonlySet<number>>(left?.expanded ?? new Set())
  // Kept through every filter, search and page. A pick holds what its row said when it was made, since
  // the row may be out of sight by the time something acts on it.
  const [selected, setSelected] = useState<Map<number, HealthPick>>(new Map())
  // The address can change the state filter or the view without a click here (Back), which lists other rows.
  const listing = `${view}:${state}`
  const [listed, setListed] = useState(listing)
  if (listed !== listing) {
    setListed(listing)
    setPage(1)
  }
  // The rest is not in the address, so Back takes it from what the entry showed last.
  const [shownEntry, setShownEntry] = useState(entryKey)
  const [shownKindLink, setShownKindLink] = useState(kindLink)
  if (shownEntry !== entryKey) {
    setShownEntry(entryKey)
    setShownKindLink(kindLink)
    const back = entries.get(entryKey)
    if (back) {
      setSearch(back.search)
      setRoot(back.root)
      setKind(back.kind)
      setFileCase(back.fileCase)
      setPage(back.page)
      setOpen(back.open)
      setExpanded(back.expanded)
    } else {
      if (fileLink) setOpen({ id: fileLink, seriesId: null })
      // A link to one kind means all of it, whatever was filtered before.
      if (kindLink && kindLink !== shownKindLink) {
        setSearch('')
        setRoot(null)
        setKind(kindLink)
        setFileCase(null)
        setPage(1)
      }
    }
  }
  useEffect(() => {
    entries.set(entryKey, { search, root, kind, fileCase, page, open, expanded })
  }, [entries, entryKey, search, root, kind, fileCase, page, open, expanded])
  // A link names the file it opens and the kind it lists all of. Once the tab shows something else the address would
  // be wrong.
  const fileOver = fileLink !== null && open?.id !== fileLink
  const kindOver = kindLink !== null && (kind !== kindLink || search !== '' || root !== null || fileCase !== null)
  useEffect(() => {
    if (!fileOver && !kindOver) return
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev)
        if (fileOver) next.delete('file')
        if (kindOver) next.delete('kind')
        return next
      },
      { replace: true },
    )
  }, [fileOver, kindOver, setParams])
  // What the bulk delete dialog will remove.
  const [deleteTargets, setDeleteTargets] = useState<DeletePlan | null>(null)
  const [deleting, setDeleting] = useState(false)
  // What a bulk action could not do, kept on screen until dismissed.
  const [report, setReport] = useState<{ summary: string; failures: DeleteReport['failures'] } | null>(null)

  const [debouncedSearch] = useDebouncedValue(search, 300)
  const filter = new URLSearchParams({ search: debouncedSearch })
  if (root) filter.set('rootId', root)
  if (kind) filter.set('kind', kind)
  if (state) filter.set('state', state)
  if (kind === 'unlinked' && fileCase) filter.set('case', fileCase)
  const filterText = filter.toString()
  const filesPath = useCallback((page: number) => `/files?page=${page}&${filterText}`, [filterText])
  const seriesPath = useCallback((page: number) => `/files/series?page=${page}&${filterText}`, [filterText])
  const mapPath = useCallback((seriesId: number) => `/files/series/${seriesId}?${filterText}`, [filterText])
  const fetchHealth = useHealthFetch()

  // The server answers the Duplicate filter with one row per set of identical copies.
  const grouped = kind === 'duplicate'
  const files = useHealthData<HealthFilesPage>(
    filesPath(view === 'files' ? page : 1),
    active && (view === 'files' || (kind !== null && ANSWERED.includes(kind))),
    scanning ? 5000 : false,
    true,
  )
  const series = useHealthData<SeriesFilesPage>(
    seriesPath(page),
    active && view === 'series',
    scanning ? 5000 : false,
    true,
  )
  // Keep placeholder rows on screen while a new filter loads, but block selection and bulk actions
  // until the response for the active filter arrives.
  const filesStale = files.isPlaceholderData || search !== debouncedSearch
  const currentFiles = filesStale ? undefined : files.data
  const filesTotal = files.data?.total
  const seriesStale = series.isPlaceholderData || search !== debouncedSearch
  const stale = view === 'series' ? seriesStale : filesStale
  useClampedPage(page, setPage, stale ? undefined : view === 'series' ? series.data?.total : files.data?.total)

  // The list scrolls, so a failure says so in a toast. The toast that offers Undo says itself when that fails.
  const action = useHealthAction({ silent: false })
  const undo = useHealthAction()
  const { mutateAsync: findSources } = useAutoMatchSources()
  const refilter = (apply: () => void) => {
    apply()
    setPage(1)
  }
  const pickKind = (value: string | null) =>
    refilter(() => {
      setKind(value)
      setFileCase(null)
    })
  const bulk = (path: string, body: { fileIds: number[]; [option: string]: unknown }, done?: () => void) => {
    if (path === '/findings/review') willLeave(...body.fileIds.map((id) => `health-file:${id}`))
    action.mutate(
      { path, body },
      {
        onSuccess: () => {
          setSelected((now) => withoutPicks(now, body.fileIds))
          done?.()
        },
      },
    )
  }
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
        seriesId: file.seriesId ?? undefined,
      },
    ])
  const toggle = (entries: [number, HealthPick][], on: boolean) => {
    if (stale) return
    if (on) setSelected((now) => addPicks(now, entries))
    else {
      const off = new Set(entries.map(([id]) => id))
      setSelected((now) => new Map([...now].filter(([id]) => !off.has(id))))
    }
  }
  const pageEntries = files.data?.items.flatMap(rowEntries) ?? []
  const pageIds = pageEntries.map(([id]) => id)
  const seriesPicks = picksBySeries(selected)
  const pageRows = series.data?.items ?? []
  const pageCount = view === 'series' ? pageRows.length : pageIds.length
  // Picks stay through every filter, so the number of them says nothing about the files a row lists now: its map does.
  const pickedRows = view === 'series' ? pageRows.filter((row) => seriesPicks.has(row.id)) : []
  const pickedMaps = useQueries({
    queries: pickedRows.map((row) => ({ ...healthQuery<SeriesMap>(mapPath(row.id)), enabled: active && !seriesStale })),
  })
  const rowPicks = new Map(
    pickedRows.map((row, at) => {
      const map = pickedMaps[at].data
      return [row.id, map ? pickedOf(selected, map) : 'some'] as const
    }),
  )
  const pagePicked =
    pageCount > 0 &&
    (view === 'series'
      ? pageRows.every((row) => rowPicks.get(row.id) === 'all')
      : pageIds.every((id) => selected.has(id)))
  const pickedOnPage =
    view === 'series'
      ? [...rowPicks.values()].filter((picked) => picked !== 'none').length
      : pageIds.filter((id) => selected.has(id)).length

  // A row of a series doesn't hold its files, so what acts on them asks for its map first.
  const failed = (error: unknown) => notifications.show({ color: 'var(--danger)', message: errorText(error) })
  const listedOf = async (row: SeriesFilesRow) =>
    (await fetchHealth<SeriesMap>(mapPath(row.id))).files.filter((file) => file.listed)
  const toggleSeries = async (rows: SeriesFilesRow[], on: boolean) => {
    if (seriesStale) return
    try {
      const entries = (await Promise.all(rows.map(async (row) => (await listedOf(row)).map((file) => mapPick(file, row.id))))).flat()
      if (!on) {
        setSelected((now) => withoutPicks(now, entries.map(([id]) => id)))
        return
      }
      setSelected((now) => {
        const next = addPicks(now, entries)
        // One picked in the list of files may not have known the series whose folder it sits in.
        for (const [id, { seriesId }] of entries) next.set(id, { ...next.get(id)!, seriesId })
        return next
      })
    } catch (error) {
      failed(error)
    }
  }
  const togglePage = (on: boolean) => {
    if (view === 'series') void toggleSeries(pageRows, on)
    else toggle(pageEntries, on)
  }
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
  const tooMany = (count: number) => (count > CALL_MAX ? t`No more than 500 files at a time` : undefined)
  const moves = kind === 'missing' ? files.data?.moves : undefined
  const cases = kind === 'unlinked' ? files.data?.cases : undefined
  const selectedCount = selected.size

  const pagePickBox = useRef<HTMLInputElement>(null)
  const clearPicks = useCallback((restoreFocus: boolean) => {
    setSelected(new Map())
    if (restoreFocus) pagePickBox.current?.focus({ preventScroll: true })
  }, [])

  const requestedText = (r: BulkResult) => {
    const requested = r.requested ?? 0
    const verifying = r.verifying ?? 0
    return verifying > 0
      ? t`Requested ${requested}. ${verifying} only indexed so far are being read in full first; request those again once that finishes.`
      : plural(requested, { one: 'Requested # replacement', other: 'Requested # replacements' })
  }
  const updatedText = ({ updated = 0 }: BulkResult) => plural(updated, { one: 'Updated # record', other: 'Updated # records' })

  // Which row's action is under way: the mutation it shares with every other one doesn't say.
  const [seriesRun, setSeriesRun] = useState<{ id: number; what: SeriesRun; asking: boolean } | null>(null)
  const seriesPending = (row: SeriesFilesRow, what: SeriesRun) =>
    seriesRun?.id === row.id && seriesRun.what === what && (seriesRun.asking || action.isPending)
  /** Acts on every file a series lists. A replacement names the series, everything else its files. */
  const runSeries = async (row: SeriesFilesRow, what: SeriesRun) => {
    if (seriesStale || action.isPending) return
    if (what === 'download') {
      setSeriesRun({ id: row.id, what, asking: false })
      const body = { groups: ['missing', 'damaged'], search: debouncedSearch, rootId: root ? Number(root) : null, kind, state }
      bulkWithReport(`/files/series/${row.id}/repairs`, body, requestedText)
      return
    }
    setSeriesRun({ id: row.id, what, asking: true })
    if (what === 'sources') {
      try {
        const { queued } = await findSources([row.id])
        notifications.show({
          message: plural(queued, { one: 'Looking for sources for # series', other: 'Looking for sources for # series' }),
        })
      } catch {
        // This call reports its own failure.
      }
      setSeriesRun(null)
      return
    }
    let files: SeriesMapFile[]
    try {
      files = await listedOf(row)
    } catch (error) {
      setSeriesRun(null)
      failed(error)
      return
    }
    setSeriesRun({ id: row.id, what, asking: false })
    const fileIds = files.map((file) => file.id)
    const count = fileIds.length
    const done = (message: string) => () => notifications.show({ color: 'var(--ok)', message })
    const scan = { ...(count > CALL_MAX ? { seriesId: row.id } : {}), fileIds: count > CALL_MAX ? [] : fileIds, force: true }
    if (what === 'delete') setDeleteTargets(planDelete(new Map(files.map((file) => mapPick(file, row.id)))))
    else if (what === 'rescan') bulk('/scans', scan, done(plural(count, { one: 'Rescanning # file', other: 'Rescanning # files' })))
    else if (what === 'verify')
      bulk('/scans', { ...scan, verify: true }, done(plural(count, { one: 'Verifying # file', other: 'Verifying # files' })))
    else if (what === 'acknowledged' || what === 'ignored') {
      willLeave(`health-series:${row.id}`)
      const did =
        what === 'ignored'
          ? plural(count, { one: 'Ignored # file', other: 'Ignored # files' })
          : plural(count, { one: 'Acknowledged # file', other: 'Acknowledged # files' })
      // Reopening takes every finding of a file, so one that had been answered before has no way back.
      const undoable = !files.some((file) => file.reviewed)
      bulk('/findings/review', { fileIds, state: what }, () => {
        if (!undoable) return done(did)()
        notifications.undo({
          name: row.title,
          did,
          cover: row.coverUrl,
          onUndo: () => {
            willReturn(`health-series:${row.id}`)
            return undo.mutateAsync({ path: '/findings/review', body: { fileIds, state: 'open' } })
          },
        })
      })
    } else if (what === 'import') {
      // An import takes in the whole folder of the series, so the first files stand for the rest.
      const importable = files.filter((file) => file.importable).map((file) => file.id)
      bulkWithReport('/imports', { fileIds: importable.slice(0, CALL_MAX) }, ({ linked = 0 }) =>
        plural(linked, { one: 'Imported # archive', other: 'Imported # archives' }),
      )
    } else {
      const resized = files.filter((file) => file.group === 'sizeMismatch').map((file) => file.id)
      bulkWithReport('/records/refresh', { fileIds: resized.slice(0, CALL_MAX) }, updatedText)
    }
  }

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
                requestedText,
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
                updatedText,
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
    setSelected((now) => withoutPicks(now, settledBy(plan, remaining)))
    const deletedCount = deleted
    const failedCount = failures.length
    const leftCount = remaining.size
    const onlyRecords = plan.gone === plan.files.length + plan.spares.length
    const done = onlyRecords
      ? plural(deleted, { one: 'Cleared # record', other: 'Cleared # records' })
      : plural(deleted, { one: 'Deleted # archive', other: 'Deleted # archives' })
    if (failedCount > 0) setReport({ summary: t`${deletedCount} deleted, ${failedCount} refused:`, failures })
    else setReport(null)
    // The action's own toast says why a call failed. This says how far it got.
    if (stopped !== undefined && deleted > 0)
      notifications.show({
        color: 'var(--warn)',
        message: `${done}, ${plural(leftCount, { one: '# is still there', other: '# are still there' })}`,
      })
    else if (stopped === undefined && failedCount === 0 && deleted > 0) notifications.show({ color: 'var(--ok)', message: done })
  }

  return {
    state,
    view,
    open,
    setOpen,
    expanded,
    setExpanded,
    series,
    seriesStale,
    stale,
    filesPath,
    seriesPath,
    mapPath,
    seriesPicks,
    rowPicks,
    toggleSeries,
    togglePage,
    seriesPending,
    runSeries,
    search,
    setSearch,
    root,
    setRoot,
    kind,
    setKind,
    fileCase,
    setFileCase,
    page,
    setPage,
    selected,
    debouncedSearch,
    grouped,
    files,
    filesStale,
    currentFiles,
    filesTotal,
    action,
    refilter,
    pickKind,
    deleteTargets,
    setDeleteTargets,
    deleting,
    deleteFiles,
    report,
    setReport,
    bulkWithReport,
    rowEntries,
    toggle,
    pageCount,
    pagePicked,
    pickedOnPage,
    deletePlan,
    deletableCount,
    sparesTotal,
    sparesShown,
    moves,
    cases,
    selectedCount,
    pagePickBox,
    clearPicks,
    bulkActions,
    bulkMore,
  }
}

export type FilesTabState = ReturnType<typeof useFilesTab>
