import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { ActionIcon, Anchor, Button, Group } from '@mantine/core'
import { IconBell, IconSettings } from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useDiscoverFeed, type CatalogueCredit, type DiscoverRail, type RecommendationItem } from '../../api/hooks'
import {
  FOLLOWING_RAIL_KEY,
  FOLLOWING_RAIL_MONTHS,
  followingFeedRequest,
  sameCredit,
  useFollowedCreators,
  useSaveFollowedCreators,
} from '../../api/following'
import { CREDIT_ROLE_LABELS } from '../CreditPicker'
import type { OpenItem } from '../ui/DiscoverRail'
import { sectionSource } from '../../api/shortlist'
import { EmptyState } from '../ui/EmptyState'
import { Modal } from '../ui/Modal'
import { ListError, listState } from '../ui/ListState'
import { isOfflineUnavailable } from '../../api/client'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import { RailSkeleton } from '../ui/RailSkeleton'
import { SectionHeader } from '../ui/SectionHeader'
import { RailEndCard } from '../ui/RailEndCard'
import { useWideCards, type Held } from '../ui/railPairs'
import { Tooltip } from '../ui/Tooltip'
import { CatalogueRail } from '../ui/WideCard'
import { TagChip } from '../ui/TagChip'
import { useLabel } from '../../i18n-context'

/** Whether this browser last saw the reader follow nobody, so a load does not hold a rail that then goes. */
const FOLLOWS_NOBODY_KEY = 'maki.following.none'

function followsNobody(): boolean {
  try {
    return localStorage.getItem(FOLLOWS_NOBODY_KEY) === '1'
  } catch {
    return false
  }
}

export function creatorHref(c: CatalogueCredit) {
  return `/creator/${encodeURIComponent(c.name)}${c.role ? `?role=${c.role}` : ''}`
}

/** What the rail holds, for the pairing of short rails: the same queries, so no request of its own. */
export function useFollowingHeld(enabled: boolean, limit: number): Held | undefined {
  const { data: followed } = useFollowedCreators(enabled)
  const request = enabled ? followingFeedRequest(followed?.creators, limit) : null
  const { data: items } = useDiscoverFeed(request, true)
  if (!enabled || (followed && !request)) return { count: 0 }
  if (!followed || !items) return { count: null }
  // With creators and nothing new it says so in a box, which is no rail.
  return items.length > 0 ? { count: items.length } : undefined
}

/**
 * The last year's catalogue titles credited to anyone the reader follows, minus what they own or have
 * liked, disliked, hidden or marked seen. Renders
 * nothing for somebody who follows nobody: the follow button on a creator page is how it starts.
 */
export function FollowingRail({
  enabled,
  limit,
  seriesIdFor,
  onOpen,
  onShowMore,
}: {
  enabled: boolean
  limit: number
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  /** Opens the rail's expanded view, with its creators loaded as the filter. */
  onShowMore: (rail: DiscoverRail) => void
}) {
  const { t } = useLingui()
  const [managing, setManaging] = useState(false)
  const followedQuery = useFollowedCreators(enabled)
  const { data: followed } = followedQuery
  const [nobodyLastTime] = useState(followsNobody)
  const followsNone = followed ? (followed.creators?.length ?? 0) === 0 : undefined
  useEffect(() => {
    if (followsNone === undefined) return
    try {
      if (followsNone) localStorage.setItem(FOLLOWS_NOBODY_KEY, '1')
      else localStorage.removeItem(FOLLOWS_NOBODY_KEY)
    } catch {
      // Storage can be unavailable; the rail then shows its skeleton while it loads, as before.
    }
  }, [followsNone])
  const creators = followed?.creators ?? []
  const request = enabled ? followingFeedRequest(creators, limit) : null
  const feed = useDiscoverFeed(request, true)
  const { data: items } = feed
  const loading = listState(followedQuery) === 'pending' || (request !== null && listState(feed) === 'pending')
  const narrow = useWideCards(items?.length)

  if (!enabled) return null

  const title = t`New from creators you follow`
  const expanded: DiscoverRail = {
    key: FOLLOWING_RAIL_KEY,
    title,
    feed: 'Popular',
    genre: null,
    items: items ?? [],
    filters: { credits: creators },
    sort: 'newest',
    excludeInteracted: true,
    releasedWithinMonths: FOLLOWING_RAIL_MONTHS,
  }

  const failed = (followedQuery.isError && !followed) ? followedQuery : (request && feed.isError && !items) ? feed : null

  return (
    <>
      {listState(followedQuery) === 'pending' && nobodyLastTime ? null : loading ? (
        <RailSkeleton title />
      ) : failed ? (
        <div>
          <SectionHeader icon={IconBell} title={title} />
          {isOfflineUnavailable(failed.error) ? (
            <EmptyState compact framed title={t`Not available offline`} />
          ) : (
            <ListError title={t`Couldn't load new titles from creators you follow`} error={failed.error} onRetry={failed.refetch} />
          )}
        </div>
      ) : creators.length > 0 ? (
        <div>
          <SectionHeader
            icon={IconBell}
            title={title}
            count={items?.length}
            action={
              // In a shared row all of its titles are there already.
              narrow ? (
                <Tooltip label={t`Manage`}>
                  <ActionIcon variant="subtle" color="var(--ink-2)" aria-label={t`Manage`} onClick={() => setManaging(true)}>
                    <IconSettings size={16} />
                  </ActionIcon>
                </Tooltip>
              ) : (
                <Group gap={4} wrap="nowrap">
                  <Button
                    variant="subtle"
                    size="xs"
                    leftSection={<IconSettings size={16} />}
                    onClick={() => setManaging(true)}
                  >
                    <Trans>Manage</Trans>
                  </Button>
                  <Button variant="subtle" size="xs" onClick={() => onShowMore(expanded)}>
                    <Trans>Show all</Trans>
                  </Button>
                </Group>
              )
            }
            chevron={!narrow}
          />
          {items && items.length > 0 ? (
            <CatalogueRail
              items={items}
              seriesIdFor={seriesIdFor}
              onOpen={onOpen}
              savedFrom={sectionSource('following')}
              end={
                <RailEndCard
                  of={title}
                  items={items}
                  count={items.length < limit ? items.length : null}
                  order={t`Newest first`}
                  onClick={() => onShowMore(expanded)}
                />
              }
            />
          ) : (
            <EmptyState
              compact
              framed
              mood="asleep"
              title={t`Nothing new from them in the last ${FOLLOWING_RAIL_MONTHS} months that you have not seen already.`}
            />
          )}
        </div>
      ) : null}
      <FollowingManager opened={managing} creators={creators} onClose={() => setManaging(false)} />
    </>
  )
}

function FollowingManager({
  opened,
  creators,
  onClose,
}: {
  opened: boolean
  creators: CatalogueCredit[]
  onClose: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const save = useSaveFollowedCreators()

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.default}
      title={
        <ModalHeading title={t`Creators you follow`} />
      }
    >
      {creators.length === 0 ? (
        <EmptyState
          compact
          mood="asleep"
          title={t`No creators followed`}
          description={<Trans>Follow one from a creator page.</Trans>}
        />
      ) : (
        <div className="modal-list">
          {creators.map((c) => {
            const name = c.name
            return (
              <div key={`${c.role ?? ''}/${name}`} className="modal-list-row">
                <Anchor component={Link} to={creatorHref(c)} onClick={onClose} underline="hover" size="sm" fw={600} style={{ flex: 1, minWidth: 0 }}>
                  {name}
                </Anchor>
                {c.role && <TagChip size="sm" style={{ flex: 'none' }}>{renderLabel(CREDIT_ROLE_LABELS[c.role] ?? c.role)}</TagChip>}
                <Button
                  variant="subtle"
                  color="var(--neutral)"
                  size="compact-sm"
                  aria-label={t`Unfollow ${name}`}
                  disabled={save.isPending}
                  onClick={() => save.mutate(creators.filter((other) => !sameCredit(other, c)))}
                >
                  <Trans>Unfollow</Trans>
                </Button>
              </div>
            )
          })}
        </div>
      )}
      <ModalFooter status={creators.length > 0 && <Plural value={creators.length} one="# creator" other="# creators" />}>
        <Button variant="default" onClick={onClose}>
          <Trans>Close</Trans>
        </Button>
      </ModalFooter>
    </Modal>
  )
}
