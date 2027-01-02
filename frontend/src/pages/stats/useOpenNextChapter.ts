import { useCallback, useEffect, useRef, useState, type MouseEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import { continueReadingQuery } from '../../api/reader'

/** Counts the presses in every list, so that only the last one leads somewhere. */
let presses = 0

/**
 * Opens a series at its next chapter, or `otherwise` (its page) with nothing left to read. The chapter is looked
 * up on the press: the lists it is pressed in are cached for longer than a resume point holds. For the signed-in
 * reader's own lists only, since the resume point is always theirs. `waiting` is the series that was pressed,
 * until its answer is here. Somebody who has left the list by then stays where they are.
 */
export function useOpenNextChapter() {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const [waiting, setWaiting] = useState<number | null>(null)
  // Counts the times the list was left. A kept page only hides it, so it can be back before the answer.
  const left = useRef(0)
  useEffect(
    () => () => {
      left.current++
      setWaiting(null)
    },
    [],
  )
  const openNext = useCallback(
    async (seriesId: number, otherwise = `/series/${seriesId}`) => {
      const press = ++presses
      const visit = left.current
      setWaiting(seriesId)
      // Without a connection it fails at once and doesn't wait for the next one.
      const at = await queryClient
        .fetchQuery({ ...continueReadingQuery(seriesId), staleTime: 0, retry: false, networkMode: 'always' })
        .catch(() => null)
      if (visit !== left.current) return
      if (press === presses) navigate(at ? `/read/${at.chapterId}` : otherwise)
      setWaiting((now) => (now === seriesId ? null : now))
    },
    [queryClient, navigate],
  )
  return { openNext, waiting }
}

/** A press that a link should not handle by itself: a new tab or window still goes to the series. */
export const isPlainPress = (e: MouseEvent) =>
  e.button === 0 && !e.metaKey && !e.ctrlKey && !e.shiftKey && !e.altKey
