import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { plural, t as staticT } from '@lingui/core/macro'
import { Trans } from '@lingui/react/macro'
import { useApplyAnimeResume, useDismissAnimeResume } from '../../api/animeResume'
import { errorText } from '../../api/errorText'
import { useClearDelisted } from '../../api/hooks'
import { notifications } from '../../lib/toast'
import { notify } from './shared'
import type { SeriesPage } from './useSeriesPage'

/** What the Details tab keeps while another tab is open. */
export function useDetails(page: SeriesPage) {
  const { seriesId, filterCounts, animeResume, changeTab, series } = page
  const navigate = useNavigate()
  const [openSynopsis, setOpenSynopsis] = useState<string | null>(null)
  const applyAnimeResume = useApplyAnimeResume(seriesId)
  const dismissAnimeResumeMutation = useDismissAnimeResume(seriesId)
  const clearDelisted = useClearDelisted()
  // The alert fades out after Keep; holding the last ids stops its title reading 0 on the way.
  const [alertDelistedIds, setAlertDelistedIds] = useState<number[]>([])
  const delistedWithFileIds = filterCounts.delistedWithFileIds
  if (delistedWithFileIds.length > 0 && delistedWithFileIds.join() !== alertDelistedIds.join()) {
    setAlertDelistedIds(delistedWithFileIds)
  }

  const keepDelisted = (chapterIds: number[]) =>
    clearDelisted.mutate(chapterIds, {
      onSuccess: (r) => notify.ok(plural(r.cleared, { one: 'Kept # chapter', other: 'Kept # chapters' })),
    })

  const markAnimeWatched = (coveredTo: number) =>
      applyAnimeResume.mutate(
          { markWatched: true, coveredTo },
          {
            onSuccess: (result) => {
              const to = result.coveredTo
              notifications.show({ color: 'var(--ok)', message: <Trans>Marked ch. 1 to {to} watched</Trans> })
            },
          },
      )

  const readFromAnime = () => {
    if (!animeResume) return
    const resumeAt = animeResume.resumeAt
    applyAnimeResume.mutate(
        { markWatched: false },
        {
          onSuccess: (result) => {
            const chapterId = result.resumeChapterId ?? animeResume.resumeChapterId
            if (animeResume.resumeDownloaded && chapterId != null) {
              navigate(`/read/${chapterId}`)
            } else {
              changeTab('chapters')
              notify.info(staticT`Chapter ${resumeAt} is not downloaded yet`)
            }
          },
        },
    )
  }

  // Same shape as `ReadingCardMenu`'s remove: `mutateAsync` rather than `mutate` with callbacks,
  // since the callout unmounts as soon as the query invalidates and per-call callbacks would never
  // fire for a component that's gone.
  const dismissAnimeResume = async () => {
    try {
      await dismissAnimeResumeMutation.mutateAsync({})
    } catch (error) {
      notifications.show({ color: 'var(--danger)', message: errorText(error) })
      return
    }

    notifications.undo({
      autoClose: 8000,
      name: series?.displayTitle,
      cover: series?.coverUrl,
      did: staticT`Won't suggest resuming from this anime again`,
      onUndo: () => dismissAnimeResumeMutation.mutateAsync({ undo: true }),
    })
  }

  return {
    openSynopsis,
    setOpenSynopsis,
    applyAnimeResume,
    dismissAnimeResumeMutation,
    clearDelisted,
    alertDelistedIds,
    delistedWithFileIds,
    keepDelisted,
    markAnimeWatched,
    readFromAnime,
    dismissAnimeResume,
  }
}

export type DetailsState = ReturnType<typeof useDetails>
