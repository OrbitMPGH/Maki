import { useEffect, useState } from 'react'
import { Anchor, Button, Group, Skeleton, Spoiler, Stack, Text } from '@mantine/core'
import { IconExternalLink, IconMessage2, IconRefresh, IconThumbUp } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import {
  hasReviewIds,
  useCatalogueReviews,
  type MangaReview,
  type ReviewIds,
  type SeriesReviews,
} from '../../api/hooks'
import { formatList, formatNumber } from '../../format'
import { siteInfo } from '../../lib/metadataSites'
import { DUR, pacedMs } from '../../lib/motion'
import { MetadataSiteIcon } from '../MetadataSiteIcon'
import { Callout } from '../ui/Callout'
import { Panel } from '../ui/Panel'
import { ListError } from '../ui/ListState'
import { ScoreInline } from '../ui/ScoreInline'
import { SkeletonSwap } from '../ui/SkeletonSwap'
import { PanelTitle } from '../ui/PanelTitle'
import { TagChip } from '../ui/TagChip'
import { Tooltip } from '../ui/Tooltip'

/**
 * What readers made of a series: full reviews from MyAnimeList and AniList, then a couple of
 * Kitsu's one-line takes, fetched when the card opens. Each carries its site's logo.
 *
 * Heads the column beside the synopsis, so the reviews are in view when the modal opens however
 * long the synopsis and tags run. Renders nothing when there is no id to ask about, or when every
 * site answered and nobody has reviewed it. The modal starts the same query as it opens.
 */
export function DiscoverReviews({ providerId, ids }: { providerId: string; ids: ReviewIds }) {
  const { data, isLoading, isError, error, refetch } = useCatalogueReviews(providerId)

  // An empty bordered box at the foot of the column reads as something that broke, so only a
  // failure is worth a panel when there is nothing to show.
  const empty =
    data !== undefined && data.reviews.length === 0 && data.quickTakes.length === 0 && data.unavailable.length === 0
  // An answer that was there from the start leaves no panel; one that came later folds it away first.
  const [gone, setGone] = useState(empty)
  if (!empty && gone) setGone(false)
  useEffect(() => {
    if (!empty) return
    const id = window.setTimeout(() => setGone(true), pacedMs(DUR.medium))
    return () => window.clearTimeout(id)
  }, [empty])

  if (!hasReviewIds(ids) || gone) return null

  return (
    <div className="review-panel" data-empty={empty || undefined} inert={empty}>
      <div>
        <Panel>
          <PanelTitle order={2} icon={IconMessage2}>
            <Trans>Reviews</Trans>
          </PanelTitle>

          <ReviewList data={data} isLoading={isLoading} isError={isError} error={error} onRetry={refetch} />
        </Panel>
      </div>
    </div>
  )
}

/** The placeholder, the failure lines, the reviews and the quick takes, shared with the series page drawer. */
export function ReviewList({
  data,
  isLoading,
  isError = false,
  error,
  onRetry,
}: {
  data: SeriesReviews | undefined
  isLoading: boolean
  isError?: boolean
  error?: unknown
  onRetry?: () => unknown
}) {
  const { t } = useLingui()
  return (
    <SkeletonSwap
      loading={isLoading}
      on={data}
      skeleton={
        <Stack gap="xs" className="review-wait" aria-hidden>
          <Skeleton h={14} w="40%" />
          <Skeleton h={12} />
          <Skeleton h={12} />
          <Skeleton h={12} w="70%" />
        </Stack>
      }
    >
      {isError && !data && (
        <div className="review-failed">
          <ListError title={t`Couldn't load reviews`} error={error} onRetry={onRetry} />
        </div>
      )}

      {data && data.reviews.length > 0 && (
        <div className="review-list">
          {data.reviews.map((review, i) => (
            <ReviewRow key={i} review={review} />
          ))}
        </div>
      )}

      {data && data.quickTakes.length > 0 && (
        <div className="review-quick-takes">
          <Text size="xs" fw={600} c="var(--ink-3)" mb={4}>
            <Trans>Quick takes</Trans>
          </Text>
          <div className="review-list">
            {data.quickTakes.map((take, i) => (
              <article key={i} className="review-row">
                <ReviewByline review={take} />
                <Text size="sm" c="var(--ink-3)" style={{ overflowWrap: 'anywhere', lineHeight: 1.6 }}>
                  {take.text}
                </Text>
              </article>
            ))}
          </div>
        </div>
      )}

      {/* A site that didn't answer is worth saying out loud: a missing site would otherwise read as
          "nobody reviewed it there". */}
      {data && data.unavailable.length > 0 && (
        <UnansweredSites
          sites={data.unavailable}
          alone={data.reviews.length === 0 && data.quickTakes.length === 0}
          onRetry={onRetry}
        />
      )}
    </SkeletonSwap>
  )
}

function ReviewRow({ review }: { review: MangaReview }) {
  const { t } = useLingui()
  const author = review.author

  return (
    <article className="review-row">
      <ReviewByline review={review} />
      {review.title && (
        <Text size="sm" fw={600} c="var(--ink-hi)" mb={4} style={{ overflowWrap: 'anywhere' }}>
          {review.title}
        </Text>
      )}
      <Spoiler
        maxHeight={72}
        showLabel={t`Show more`}
        hideLabel={t`Show less`}
        attributes={{ content: { 'aria-label': t`Review by ${author}` } }}
      >
        <Text size="sm" c="var(--ink-3)" style={{ whiteSpace: 'pre-line', overflowWrap: 'anywhere', lineHeight: 1.6 }}>
          {review.text}
        </Text>
      </Spoiler>
    </article>
  )
}

/** Site logo, score, author, sentiment tags and upvotes, with the link to the full review on the right. */
function ReviewByline({ review }: { review: MangaReview }) {
  const likes = review.likes ?? 0
  const helpful = plural(likes, {
    one: '# reader found this helpful',
    other: '# readers found this helpful',
  })

  return (
    // Top-aligned, so when the byline wraps the link stays on its first line instead of between two.
    <Group justify="space-between" align="flex-start" wrap="nowrap" mb={6} gap="xs">
      <Group gap="xs" wrap="wrap" style={{ minWidth: 0 }}>
        <SourceMark site={review.source} />
        {review.score != null && (
          <ScoreInline score={review.score * 10} />
        )}
        <Text size="sm" fw={600} c="var(--ink-hi)">
          {review.author}
        </Text>
        {review.tags.map((tag) => (
          <TagChip key={tag} size="sm">
            {tag}
          </TagChip>
        ))}
        {likes > 0 && (
          <Tooltip label={helpful}>
            <span className="review-likes" role="img" aria-label={helpful}>
              <IconThumbUp size={12} aria-hidden />
              {formatNumber(likes)}
            </span>
          </Tooltip>
        )}
      </Group>
      {review.url && (
        <Anchor
          href={review.url}
          target="_blank"
          rel="noopener noreferrer"
          size="xs"
          c="var(--ink-3)"
          underline="hover"
          style={{ whiteSpace: 'nowrap', display: 'flex', alignItems: 'center', minHeight: 22 }}
        >
          <Group gap={3} wrap="nowrap">
            <Trans>Full review</Trans> <IconExternalLink size={12} />
          </Group>
        </Anchor>
      )}
    </Group>
  )
}

/** The review's site as its logo, named by the tooltip and to screen readers. */
function SourceMark({ site }: { site: string }) {
  const { t } = useLingui()
  const { label, short } = siteInfo(site)

  return (
    <Tooltip label={t`From ${label}`}>
      <span style={{ display: 'inline-flex', flex: 'none' }} role="img" aria-label={t`From ${label}`}>
        <MetadataSiteIcon site={site} monogram={short} size={20} />
      </span>
    </Tooltip>
  )
}

/** One box for every site that did not answer, so it cannot pass for the text of the review above. `alone` is when there is none. */
function UnansweredSites({ sites, alone, onRetry }: { sites: string[]; alone: boolean; onRetry?: () => unknown }) {
  const [retrying, setRetrying] = useState(false)
  const names = formatList(sites.map((site) => siteInfo(site).label))
  const count = sites.length

  const retry = async () => {
    setRetrying(true)
    try {
      await onRetry?.()
    } finally {
      setRetrying(false)
    }
  }

  return (
    <div className={alone ? 'review-wait' : undefined}>
      <Callout
        role="status"
        mt={alone ? undefined : 'md'}
        actions={
          onRetry && (
            <Button
              size="xs"
              variant="default"
              leftSection={<IconRefresh size={16} />}
              loading={retrying}
              onClick={() => void retry()}
            >
              <Trans>Try again</Trans>
            </Button>
          )
        }
      >
        {alone
          ? plural(count, {
              one: `No reviews right now. ${names} didn't respond.`,
              other: `No reviews right now. ${names} didn't respond.`,
            })
          : plural(count, {
              one: `${names} didn't respond, so its reviews are missing for now.`,
              other: `${names} didn't respond, so their reviews are missing for now.`,
            })}
      </Callout>
    </div>
  )
}
