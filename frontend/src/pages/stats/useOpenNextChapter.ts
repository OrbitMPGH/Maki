import { useCallback, type MouseEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import { continueReadingQuery } from '../../api/reader'

/**
 * Opens a series at its next chapter, or its page with nothing left to read. The chapter is looked up on
 * the press: the lists it is pressed in are cached for longer than a resume point holds. For the signed-in
 * reader's own lists only, since the resume point is always theirs.
 */
export function useOpenNextChapter() {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  return useCallback(
    async (seriesId: number) => {
      const at = await queryClient.fetchQuery({ ...continueReadingQuery(seriesId), staleTime: 0 }).catch(() => null)
      navigate(at ? `/read/${at.chapterId}` : `/series/${seriesId}`)
    },
    [queryClient, navigate],
  )
}

/** A press that a link should not handle by itself: a new tab or window still goes to the series. */
export const isPlainPress = (e: MouseEvent) =>
  e.button === 0 && !e.metaKey && !e.ctrlKey && !e.shiftKey && !e.altKey
