import { useCallback, useState } from 'react'

const STORAGE_KEY = 'maki-reader-pair-shift'
// Chapters remembered on this device; the oldest drop off.
const KEPT = 200

type Entry = [chapter: string, runs: number[]]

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

function save(chapter: string, runs: ReadonlySet<number>) {
  const entries = readAll().filter(([key]) => key !== chapter)
  if (runs.size > 0) entries.push([chapter, [...runs]])
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(entries.slice(-KEPT)))
  } catch {
    // Storage blocked: the shift lasts as long as the chapter is open.
  }
}

const load = (chapter: string): ReadonlySet<number> =>
  new Set(readAll().find(([key]) => key === chapter)?.[1].filter(Number.isInteger))

/**
 * The runs of pages, by first page index, whose double-page pairing the reader shifted by one. Kept
 * per chapter file on this device, so a volume read over several days stays put; a re-download can
 * have other pages and starts over. With `remember` off (Incognito) nothing is stored.
 */
export function usePairShift(chapterId: number, pageVersion: string | undefined, remember: boolean) {
  const chapter = `${chapterId}:${pageVersion ?? ''}`
  const [state, setState] = useState(() => ({ chapter, runs: load(chapter) }))
  let runs = state.runs
  if (state.chapter !== chapter) {
    runs = load(chapter)
    setState({ chapter, runs })
  }

  const toggle = useCallback(
    (start: number) => {
      const next = new Set(runs)
      if (!next.delete(start)) next.add(start)
      setState({ chapter, runs: next })
      if (remember) save(chapter, next)
    },
    [chapter, runs, remember],
  )

  return { shifted: runs, toggle }
}
