import { useCallback, useState } from 'react'
import type { UpgradeScanResultDto } from '../../api/upgrades'
import type { PickChapter } from '../../components/SourceCompareModal'

/** Every window of the series page, and what it is opened with. `undefined` needs nothing. */
export interface SeriesWindowData {
  // From the hero and its menu
  downloadAll: undefined
  nextCount: undefined
  releases: undefined
  request: undefined
  rename: undefined
  comicInfo: undefined
  move: undefined
  editMetadata: undefined
  linkMetadata: undefined
  metadataHistory: undefined
  scanlationGroups: undefined
  undoConversion: undefined
  removeOffline: undefined
  archive: undefined
  restore: undefined
  removeFiles: undefined
  removeSeries: undefined
  // From the chapter table
  notes: number
  pickSource: PickChapter
  upgradeResult: UpgradeScanResultDto
  relink: undefined
  editChapters: number[]
  linkChapters: number[]
  deleteFiles: number[]
  removeChapters: undefined
}

type WindowName = keyof SeriesWindowData
type Entry = { open: boolean; data: unknown; times: number }

/** Which windows are open. `open('notes', chapterId)` from anywhere; `SeriesWindows` and `ChapterWindows` draw them. */
export function useSeriesWindows() {
  const [entries, setEntries] = useState<Partial<Record<WindowName, Entry>>>({})
  const open = useCallback(
    <K extends WindowName>(name: K, ...[data]: SeriesWindowData[K] extends undefined ? [] : [SeriesWindowData[K]]) =>
      setEntries((now) => ({ ...now, [name]: { open: true, data, times: (now[name]?.times ?? 0) + 1 } })),
    [],
  )
  const close = useCallback(
    (name: WindowName) =>
      setEntries((now) => {
        const entry = now[name]
        return entry?.open ? { ...now, [name]: { ...entry, open: false } } : now
      }),
    [],
  )
  return {
    open,
    close,
    isOpen: (name: WindowName) => entries[name]?.open ?? false,
    /** What it is open with; null while closed. */
    shown: <K extends WindowName>(name: K) =>
      entries[name]?.open ? (entries[name].data as SeriesWindowData[K]) : null,
    /** What it was last opened with, still there while it closes. */
    kept: <K extends WindowName>(name: K) => (entries[name] ? (entries[name].data as SeriesWindowData[K]) : null),
    /** How often it was opened, which is how a window knows to start afresh. */
    times: (name: WindowName) => entries[name]?.times ?? 0,
  }
}

export type SeriesWindowsState = ReturnType<typeof useSeriesWindows>

/** What someone fills in in a window: it starts from `initial` each time that window opens. */
export function useOpened<T extends object>(windows: SeriesWindowsState, name: WindowName, initial: T) {
  const times = windows.times(name)
  const [state, setState] = useState({ times, value: initial })
  if (state.times !== times) setState({ times, value: initial })
  const change = (next: Partial<T>) => setState((now) => ({ ...now, value: { ...now.value, ...next } }))
  return [state.value, change] as const
}
