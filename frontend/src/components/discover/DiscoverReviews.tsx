import { Anchor, Group, Skeleton, Spoiler, Stack, Text } from '@mantine/core'
import { IconExternalLink, IconMessage2, IconThumbUp } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { hasReviewIds, useCatalogueReviews, type MangaReview, type ReviewIds, type SeriesReviews } from '../../api/hooks'
import { formatNumber } from '../../format'
import { siteInfo } from '../../lib/metadataSites'
import { MetadataSiteIcon } from '../MetadataSiteIcon'
import { Panel } from '../ui/Panel'
import { ListError } from '../ui/ListState'
import { Note } from '../ui/Note'
import { ScoreInline } from '../ui/ScoreInline'
import { PanelTitle } from '../ui/PanelTitle'
import { TagChip } from '../ui/TagChip'
import { Tooltip } from '../ui/Tooltip'

export function DiscoverReviews({ providerId, ids }: { providerId: string; ids: ReviewIds }) {
  const { data, isLoading, isError, error, refetch } = useCatalogueReviews(providerId)
  if (!hasReviewIds(ids)) return null
  if (data && data.reviews.length === 0 && data.quickTakes.length === 0 && data.unavailable.length === 0) return null
  return (
    <Panel>
      <PanelTitle order={2} icon={IconMessage2}><Trans>Reviews</Trans></PanelTitle>
      <ReviewList data={data} isLoading={isLoading} isError={isError} error={error} onRetry={refetch} />
    </Panel>
  )
}

export function ReviewList({ data, isLoading, isError = false, error, onRetry }:  { data: SeriesReviews | undefined; isLoading: boolean; isError?: boolean; error?: unknown; onRetry?: () => unknown }) {
  const { t } = useLingui()
  return (
    <>
      {isLoading && (<Stack gap="xs" mt="md" aria-hidden><Skeleton h={14} w="40%" /><Skeleton h={12} /><Skeleton h={12} /><Skeleton h={12} w="70%" /></Stack>)}
      {isError && !data && (<div style={{ marginTop: 'var(--mantine-spacing-sm)' }}><ListError title={t`Couldn't load reviews`} error={error} onRetry={onRetry} /></div>)}
      {data && data.reviews.length > 0 && (<div className="review-list"> {data.reviews.map((review, i) => (<ReviewRow key={i} review={review} />))} </div>)}
      {data && data.quickTakes.length > 0 && (
        <div className="review-quick-takes">
          <Text size="xs" fw={600} c="var(--ink-3)" mb={4}><Trans>Quick takes</Trans></Text>
          <div className="review-list">
            {data.quickTakes.map((take, i) => (
              <article key={i} className="review-row">
                <ReviewByline review={take} />
                <Text size="sm" c="var(--ink-3)" style={{ overflowWrap: 'anywhere', lineHeight: 1.6 }}> {take.text} </Text>
              </article>
            ))}
          </div>
        </div>
      )}
      {data?.unavailable.map((site) => (<UnavailableNote key={site} site={site} />))}
    </>
  )
}

function ReviewRow({ review }: { review: MangaReview }) {
  const { t } = useLingui()
  const author = review.author
  return (
    <article className="review-row">
      <ReviewByline review={review} />
      {review.title && (<Text size="sm" fw={600} c="var(--ink-hi)" mb={4} style={{ overflowWrap: 'anywhere' }}> {review.title} </Text>)}
      <Spoiler maxHeight={72} showLabel={t`Show more`} hideLabel={t`Show less`} attributes={{ content: { 'aria-label': t`Review by ${author}` } }}>
        <Text size="sm" c="var(--ink-3)" style={{ whiteSpace: 'pre-line', overflowWrap: 'anywhere', lineHeight: 1.6 }}> {review.text} </Text>
      </Spoiler>
    </article>
  )
}

function ReviewByline({ review }: { review: MangaReview }) {
  const likes = review.likes ?? 0
  const helpful = plural(likes, {
    one: '# reader found this helpful',
    other: '# readers found this helpful',
  })
  return (
    <Group justify="space-between" align="flex-start" wrap="nowrap" mb={6} gap="xs">
      <Group gap="xs" wrap="wrap" style={{ minWidth: 0 }}>
        <SourceMark site={review.source} />
        {review.score != null && (<ScoreInline score={review.score * 10} />)}
        <Text size="sm" fw={600} c="var(--ink-hi)"> {review.author} </Text>
        {review.tags.map((tag) => (<TagChip key={tag} size="sm"> {tag} </TagChip>))}
        {likes > 0 && (
          <Tooltip label={helpful}><span className="review-likes tnum" role="img" aria-label={helpful}><IconThumbUp size={12} aria-hidden />{formatNumber(likes)}</span></Tooltip>
        )}
      </Group>
      {review.url && (
        <Anchor
          href={review.url} target="_blank" rel="noopener noreferrer" size="xs" c="var(--ink-3)" underline="hover"
          style={{ whiteSpace: 'nowrap', display: 'flex', alignItems: 'center', minHeight: 22 }}
        >
          <Group gap={3} wrap="nowrap"><Trans>Full review</Trans> <IconExternalLink size={12} /></Group>
        </Anchor>
      )}
    </Group>
  )
}

function SourceMark({ site }: { site: string }) {
  const { t } = useLingui()
  const { label, short } = siteInfo(site)
  return (
    <Tooltip label={t`From ${label}`}>
      <span style={{ display: 'inline-flex', flex: 'none' }} role="img" aria-label={t`From ${label}`}><MetadataSiteIcon site={site} monogram={short} size={20} /></span>
    </Tooltip>
  )
}

function UnavailableNote({ site }: { site: string }) {
  const { label } = siteInfo(site)
  return <Note tone="warn" mt><Trans>{label} didn't respond, so its reviews are missing for now.</Trans> </Note>
}
