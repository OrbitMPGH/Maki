import { useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import {
  useHealthData,
  useHealthFetch,
  type FileDetail,
  type HealthFilesPage,
  type OperationDetail,
  type SeriesFilesPage,
  type SeriesMap,
  type SeriesMapFile,
} from '../../api/health'
import { useListKeys, type ListPane } from '../../lib/useListKeys'
import { PAGE_SIZE } from './shared'
import type { FilesTabState, OpenFile } from './useFilesTab'

/** Presses closer together than this are one walk, which loads where it ends (as in `useListKeys`). */
const SETTLE_MS = 200

/** `key`, once it stands still. */
function useSettled(key: number | null): number | null {
  const [settled, setSettled] = useState(key)
  const last = useRef(-Infinity)
  useEffect(() => {
    const now = performance.now()
    const quick = now - last.current < SETTLE_MS
    last.current = now
    const timer = window.setTimeout(() => setSettled(key), quick ? SETTLE_MS : 0)
    return () => window.clearTimeout(timer)
  }, [key])
  return settled
}

const NO_FILES: number[] = []

/** The file whose details are open: what is loaded for it, and which one comes before and after it. */
export function useFileDetails(list: FilesTabState, active: boolean) {
  const { view, open, setOpen, page, setPage, files, filesStale, series, seriesStale, filesPath, seriesPath, mapPath, setExpanded } = list
  const fetchHealth = useHealthFetch()
  const queryClient = useQueryClient()
  const pane = useRef<ListPane>(null)
  const id = open?.id ?? null
  const opened = active && open !== null

  const items = files.data?.items
  const keys = useMemo(() => (view === 'files' ? (items?.map((file) => file.id) ?? NO_FILES) : NO_FILES), [view, items])
  const filesTotal = files.data?.total ?? 0
  const show = (file: OpenFile) => setOpen((now) => (now?.id === file.id ? now : file))
  const rows = useListKeys<number>({
    keys,
    picked: view === 'files' ? id : null,
    onPick: (key) => show({ id: key, seriesId: items?.find((file) => file.id === key)?.seriesId ?? null }),
    onEdge: (by) => {
      if (page + by < 1 || (page + by - 1) * PAGE_SIZE >= filesTotal) return false
      setPage(page + by)
    },
    stale: filesStale,
    pane,
  })
  const stoodStill = useSettled(id)
  const settled = view === 'files' ? rows.settled : stoodStill
  const ready = settled === id
  const detail = useHealthData<FileDetail>(`/files/${settled}`, opened && settled !== null)
  const data = ready ? detail.data : undefined

  const seriesId = open?.seriesId ?? data?.file.seriesId ?? data?.match?.seriesId ?? null
  const maps = useHealthData<SeriesMap>(mapPath(seriesId ?? 0), opened && seriesId !== null, false, true)
  // Another series' map stands in while this one loads.
  const map = maps.data?.id === seriesId ? maps.data : undefined

  /** A square the map brings into view, because it was opened from the panel. */
  const reveal = useRef<number | null>(null)
  const latest = useRef({ open, page, seriesId })
  useEffect(() => {
    latest.current = { open, page, seriesId }
  })

  const openIn = (file: SeriesMapFile, row: number) => {
    reveal.current = file.id
    setExpanded((now) => (now.has(row) ? now : new Set(now).add(row)))
    show({ id: file.id, seriesId: row })
  }

  /** The files of the rows from this place on, until one of them has something: the first, or going back the last. */
  const enterRow = async (by: 1 | -1, onPage: number, at: number): Promise<{ file: SeriesMapFile; row: number; page: number } | null> => {
    let current = onPage
    let index = at
    for (;;) {
      const rowsHere = await fetchHealth<SeriesFilesPage>(seriesPath(current))
      if (index < 0 || index >= rowsHere.items.length) {
        if (rowsHere.items.length === 0 || current + by < 1 || (current + by - 1) * PAGE_SIZE >= rowsHere.total) return null
        current += by
        if (by === 1) index = 0
        else index = (await fetchHealth<SeriesFilesPage>(seriesPath(current))).items.length - 1
        continue
      }
      const row = rowsHere.items[index]
      const listed = (await fetchHealth<SeriesMap>(mapPath(row.id))).files.filter((file) => file.listed)
      const file = by === 1 ? listed[0] : listed[listed.length - 1]
      if (file) return { file, row: row.id, page: current }
      index += by
    }
  }

  // One step at a time: what is asked for twice while the next row loads is one press.
  const walking = useRef(false)
  /** Goes on from a file to the next one the list holds, over rows and pages. */
  const walk = async (from: OpenFile, by: 1 | -1, otherwise?: () => void) => {
    const row = from.seriesId ?? latest.current.seriesId
    const here = row === null || map?.id !== row ? undefined : map.files
    const place = here?.findIndex((file) => file.id === from.id) ?? -1
    if (here && row !== null && place >= 0) {
      for (let i = place + by; i >= 0 && i < here.length; i += by) if (here[i].listed) return openIn(here[i], row)
    }
    if (walking.current) return
    walking.current = true
    const onPage = page
    const was = series.data?.items.findIndex((item) => item.id === row) ?? -1
    try {
      const now = await fetchHealth<SeriesFilesPage>(seriesPath(onPage))
      const at = now.items.findIndex((item) => item.id === row)
      // Its row went with its last file: the one after it has moved up to its place.
      const next = await enterRow(by, onPage, at >= 0 ? at + by : by === 1 ? Math.max(was, 0) : was - 1)
      // Closed, or another file opened, while this was on its way.
      if (latest.current.open?.id !== from.id) return
      if (!next) return otherwise?.()
      if (next.page !== onPage) setPage(next.page)
      openIn(next.file, next.row)
    } catch {
      // The list says that it can't load.
    } finally {
      walking.current = false
    }
  }

  const step = (by: 1 | -1) => {
    if (view === 'files') return rows.step(by)
    if (!open || seriesStale) return
    pane.current?.leave(() => void walk(open, by))
  }

  const close = () => setOpen(null)
  // The panel has closed by the time this runs, so the file is the one shown last.
  const shownLast = useRef<OpenFile | null>(null)
  useEffect(() => {
    if (open) shownLast.current = open
  }, [open])
  const returnFocus = () => {
    if (view === 'files') return rows.focus()
    document.querySelector<HTMLElement>(`[data-file="${shownLast.current?.id}"]`)?.focus({ preventScroll: true })
  }

  /** After a file is put right: the next one, or nothing when it was the last. */
  const moveOn = async (settledId: number) => {
    const { current } = latest
    if (current.open?.id !== settledId) return
    if (view === 'series') return walk(current.open, 1, close)
    const at = items?.findIndex((file) => file.id === settledId || file.copies?.some((copy) => copy.id === settledId)) ?? -1
    if (!items || at < 0) return close()
    if (items[at + 1]) return show({ id: items[at + 1].id, seriesId: items[at + 1].seriesId ?? null })
    if (page * PAGE_SIZE >= filesTotal) return close()
    try {
      // The next page starts with the file that has moved up to this one's place.
      const now = await fetchHealth<HealthFilesPage>(filesPath(page))
      const still = now.items.some((file) => file.id === items[at].id)
      const next = still ? (await fetchHealth<HealthFilesPage>(filesPath(page + 1))).items[0] : now.items[at]
      if (latest.current.open?.id !== settledId) return
      if (!next) return close()
      if (still) setPage(page + 1)
      show({ id: next.id, seriesId: next.seriesId ?? null })
    } catch {
      close()
    }
  }

  // A replacement or deletion that is looked at over the panel, and the file it is for.
  const [operation, setOperation] = useState<{ id: number; fileId: number } | null>(null)
  const closeOperation = () => {
    setOperation(null)
    if (!operation) return
    const seen = queryClient.getQueryData<OperationDetail>(['health-workspace', `/operations/${operation.id}`])
    if (seen?.operation.status === 'completed') void moveOn(operation.fileId)
  }

  let at: number | undefined
  let total: number | undefined
  if (view === 'files') {
    const index = id === null ? -1 : keys.indexOf(id)
    if (!filesStale && index >= 0) at = (page - 1) * PAGE_SIZE + index + 1
    total = files.data?.total
  } else if (series.data && !seriesStale) {
    const { items: seriesRows, before, files: all, loose } = series.data
    const row = seriesRows.findIndex((item) => item.id === seriesId)
    const index = map?.files.filter((file) => file.listed).findIndex((file) => file.id === id) ?? -1
    if (row >= 0 && index >= 0) at = before + seriesRows.slice(0, row).reduce((sum, item) => sum + item.files, 0) + index + 1
    total = all - (loose?.files ?? 0)
  }

  return {
    id,
    opened,
    ready,
    detail,
    map,
    /** Its path as the list already has it. */
    known: items?.find((file) => file.id === id),
    pane,
    rows,
    reveal,
    at,
    total,
    step,
    close,
    returnFocus,
    moveOn: (settledId: number) => void moveOn(settledId),
    /** Opens a file, after asking when something was typed in the details of another one. */
    openFile: (next: number, inSeries: number | null = null) => {
      const go = () => show({ id: next, seriesId: inSeries ?? (map?.files.some((file) => file.id === next) ? map.id : null) })
      if (open && open.id !== next && pane.current) pane.current.leave(go)
      else go()
    },
    operation,
    openOperation: (operationId: number, fileId: number) => setOperation({ id: operationId, fileId }),
    showOperation: (operationId: number) => setOperation((now) => now && { ...now, id: operationId }),
    closeOperation,
    beside: () => open !== null && pane.current?.beside === true,
  }
}

export type FileDetails = ReturnType<typeof useFileDetails>
