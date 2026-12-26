import { useCallback, useState } from 'react'
import type { PairRun } from './useSpreads'

const STORAGE_KEY = 'maki-reader-pair-shift'
// Chapters remembered on this device; the oldest drop off.
const KEPT = 200

type Entry = [chapter: string, starts: number[]]

function readAll(): Entry[] {
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '[]')
    if (!Array.isArray(stored)) return []
    return stored.filter(
      (entry): entry is Entry => Array.isArray(entry) && typeof entry[0] === 'string' && Array.isArray(entry[1]),
    )
  } catch {
    return []
  }
}

function save(chapter: string, starts: number[]) {
  const entries = readAll().filter(([key]) => key !== chapter)
  if (starts.length > 0) entries.push([chapter, starts])
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(entries.slice(-KEPT)))
  } catch {
    // Storage blocked: the shift lasts as long as the chapter is open.
  }
}

const load = (chapter: string): number[] =>
  readAll().find(([key]) => key === chapter)?.[1].filter(Number.isInteger) ?? []

const replaced = (starts: number[], run: PairRun, start: number | null): number[] => {
  const others = starts.filter((page) => page < run.start || page >= run.end)
  return start === null ? others : [...others, start]
}

/**
 * The pages this reader chose to start a double-page pair at, one per run they shifted. A page rather
 * than "shifted by one", because what a run does by itself can differ between visits: the manifest
 * may not have every page's size yet, and a PDF has none.
 *
 * Kept on this device, so a volume read over several days stays put. The page count is part of the
 * key, since a re-download with other pages needs its own; the file's version is not, since page
 * conversion and watermark cleanup change it and keep the pages. With `remember` off (Incognito)
 * nothing is stored, then or by a later shift.
 */
export function usePairStarts(chapterId: number, pageCount: number, remember: boolean) {
  const chapter = `${chapterId}:${pageCount}`
  const [state, setState] = useState(() => ({ chapter, starts: load(chapter) }))
  let starts = state.starts
  if (state.chapter !== chapter) {
    starts = load(chapter)
    setState({ chapter, starts })
  }

  /** Starts a pair at `start` within `run`, or with null lets the run pair by itself again. */
  const setStart = useCallback(
    (run: PairRun, start: number | null) => {
      setState({ chapter, starts: replaced(starts, run, start) })
      if (remember) save(chapter, replaced(load(chapter), run, start))
    },
    [chapter, starts, remember],
  )

  return { starts, setStart }
}
