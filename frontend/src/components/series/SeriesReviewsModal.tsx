import type { ReactNode } from 'react'
import { Anchor, Group, Stack } from '@mantine/core'
import { IconExternalLink, IconMessage2 } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { useSeriesReviews, type ReviewIds } from '../../api/hooks'
import { ReviewList } from '../discover/DiscoverReviews'
import { ModalHeading } from '../ui/ModalShell'
import { Modal } from '../ui/Modal'
import { EmptyState } from '../ui/EmptyState'
import { MODAL_SIZE } from '../ui/modalSizes'

/** Modal body for series reviews, loaded only once the user clicks the Reviews button. */
export function SeriesReviewsModal({
  ids,
  opened,
  onClose,
}: {
  ids: ReviewIds
  opened: boolean
  onClose: () => void
}) {
  const { t } = useLingui()
  const { data, isLoading, isError, error, refetch } = useSeriesReviews(ids, true)
  const empty = data && data.reviews.length === 0 && data.quickTakes.length === 0 && data.unavailable.length === 0

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.default}
      title={
        <span className="modal-heading-row">
          <IconMessage2 size={16} className="panel-title-icon" aria-hidden />
          <ModalHeading title={<Trans>Reviews</Trans>} />
        </span>
      }
      closeButtonProps={{ 'aria-label': t`Close` }}
    >
      <Stack gap="md">
        <div>
          <ReviewList data={data} isLoading={isLoading} isError={isError} error={error} onRetry={refetch} />
          {empty && <EmptyState compact mood="asleep" title={t`Nobody has reviewed this yet`} />}
        </div>
        <Stack gap={6}>
          {ids.malId != null && (
            <MoreLink href={`https://myanimelist.net/manga/${ids.malId}/_/reviews`}>
              <Trans>Read more on MyAnimeList</Trans>
            </MoreLink>
          )}
          {ids.aniListId != null && (
            <MoreLink href={`https://anilist.co/manga/${ids.aniListId}`}>
              <Trans>Read more on AniList</Trans>
            </MoreLink>
          )}
        </Stack>
      </Stack>
    </Modal>
  )
}

function MoreLink({ href, children }: { href: string; children: ReactNode }) {
  return (
    <Anchor href={href} target="_blank" rel="noopener noreferrer" size="sm">
      <Group gap={4}>
        {children} <IconExternalLink size={16} />
      </Group>
    </Anchor>
  )
}
