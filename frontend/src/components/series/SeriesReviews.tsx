import { useState } from 'react'
import { Button } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { IconMessage2 } from '../../lib/icons'
import { Trans } from '@lingui/react/macro'
import { prefetchSeriesReviews, type ReviewIds } from '../../api/hooks'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyWindow } from '../LazyOverlay'

const LazySeriesReviewsModal = retryableLazy(() =>
  import('./SeriesReviewsModal').then((m) => ({ default: m.SeriesReviewsModal })),
)

/**
 * A Reviews button beside the series page's metadata links, opening MyAnimeList, AniList and Kitsu
 * reviews in a dialog. Unlike the Discover modal nothing is fetched until the button is pressed:
 * every load is three outside requests, and a series already in the library rarely needs them.
 */
export function SeriesReviews({ ids }: { ids: ReviewIds }) {
  const queryClient = useQueryClient()
  const [opened, setOpened] = useState(false)

  return (
    <>
      <Button
        size="xs"
        h={28}
        variant="light"
        leftSection={<IconMessage2 size={16} />}
        onPointerEnter={LazySeriesReviewsModal.preload}
        onFocus={LazySeriesReviewsModal.preload}
        onClick={() => {
          prefetchSeriesReviews(queryClient, ids)
          setOpened(true)
        }}
      >
        <Trans>Reviews</Trans>
      </Button>

      <LazyWindow>
        {opened && <LazySeriesReviewsModal ids={ids} opened onClose={() => setOpened(false)} />}
      </LazyWindow>
    </>
  )
}
