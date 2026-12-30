import '../styles/header-panels.css'
import { ActionIcon, Badge, Button, Box, Collapse, Group, Popover, ScrollArea, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import type { CSSProperties, MouseEvent, ReactNode } from 'react'
import {
  IconAffiliate,
  IconGraphicsCard,
  IconCalendar,
  IconAlertTriangle,
  IconArrowRight,
  IconBell,
  IconBook,
  IconBooks,
  IconChevronDown,
  IconCircleArrowUp,
  IconCloudDownload,
  IconDatabase,
  IconDownload,
  IconFeather,
  IconFlag,
  IconFolder,
  IconHeartbeat,
  IconInbox,
  IconLink,
  IconLinkOff,
  IconListCheck,
  IconPackage,
  IconPencil,
  IconMessages,
  IconPuzzle,
  IconRestore,
  IconShieldLock,
  IconThumbDown,
  IconThumbUp,
  IconTrendingUp,
  IconPlayerPlay,
  IconTrophy,
  IconWand,
  type Icon,
} from '../lib/icons'
import { Link, useLocation } from 'react-router-dom'
import {
  useInbox,
  useInboxToRead,
  useInboxUnread,
  useMarkAllInboxRead,
  useMarkInboxRead,
  type InboxEventType,
  type InboxItem,
  type InboxToRead,
} from '../api/inbox'
import { useNeedsYou } from '../api/needsYou'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { alsoHappened, type InboxFold } from '../lib/inboxFeed'
import { usePhoneWidth } from '../lib/phoneWidth'
import { NeedsYouShort } from './needsYou/NeedsYouShort'
import { useNeedsYouActions } from './needsYou/useNeedsYouActions'
import { CountIndicator } from './ui/CountIndicator'
import { EmptyState } from './ui/EmptyState'
import { ListError, SkeletonRows, listState } from './ui/ListState'
import { Thumb } from './ui/Thumb'
import { SeriesLine } from './ui/SeriesLine'
import { seriesStatusVisual, statusColor } from './ui/status'
import { AchievementBadge } from '../pages/stats/AchievementBadge'
import { relativeTime } from './ui/time'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { Tooltip } from './ui/Tooltip'

/** Covers in a row, the "+4 more" among them. */
const COVERS = 5
const COVERS_ON_A_PHONE = 4

/**
 * Bell over the in-app notification inbox: what waits for you apart from downloads, which stand under the download
 * icon, then the chapters that arrived, then the last of the rest.
 * <p>
 * The badge count is its own query so it is live before anything opens the dropdown; everything else is
 * only fetched once the popover is opened, which keeps a page load to one small count request.
 */
export function NotificationBell({ position = 'bottom-end' }: { position?: 'bottom-end' | 'top-start' }) {
  const { t } = useLingui()
  const [opened, { toggle, close }] = useDisclosure(false)
  // The page has no sidebar item, so the bell is what marks it as the current place.
  const onPage = useLocation().pathname.startsWith('/notifications')
  const { data: unread } = useInboxUnread()
  const markAll = useMarkAllInboxRead()
  const actions = useNeedsYouActions()
  const count = unread?.count ?? 0

  return (
    <>
      <Popover
        width={420}
        position={position}
        withArrow
        shadow="md"
        // The bell lives in the fixed sidebar and header. An absolute dropdown rode the page's scroll
        // and was pulled back a frame later, so it jittered behind the bell.
        floatingStrategy="fixed"
        opened={opened}
        onChange={toggle}
      >
        <Popover.Target>
          <Tooltip
            label={count > 0 ? plural(count, { one: '# unread', other: '# unread' }) : t`Notifications`}
            disabled={opened}
          >
            <CountIndicator count={count}>
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                className="notification-bell"
                data-active={onPage || undefined}
                aria-label={
                  count > 0
                    ? plural(count, { one: 'Notifications, # unread', other: 'Notifications, # unread' })
                    : t`Notifications`
                }
                onClick={toggle}
              >
                <IconBell size={19} />
              </ActionIcon>
            </CountIndicator>
          </Tooltip>
        </Popover.Target>

        <Popover.Dropdown p={0} className="header-panel" aria-labelledby={undefined} aria-label={t`Notifications`}>
          <div className="header-panel-head">
            <span className="header-panel-title">
              <Trans>Notifications</Trans>
            </span>
            {count > 0 && (
              <Button variant="subtle" size="compact-sm" onClick={() => markAll.mutate()}>
                <Trans>Mark all read</Trans>
              </Button>
            )}
          </div>
          <BellPanel actions={actions} onClose={close} />
          <div className="header-panel-foot">
            <Button component={Link} to="/notifications" variant="subtle" size="xs" fullWidth onClick={close}>
              <Trans>Show all</Trans>
            </Button>
          </div>
        </Popover.Dropdown>
      </Popover>
      {actions.windows}
    </>
  )
}

function BellPanel({ actions, onClose }: { actions: ReturnType<typeof useNeedsYouActions>; onClose: () => void }) {
  const { t } = useLingui()
  const manages = useAuth().can('ManageDownloadQueue')
  const inbox = useInbox()
  const toRead = useInboxToRead(true)
  const all = useNeedsYou()
  // The same answer the download icon counts from, so a download leaves this panel exactly while it stands in that one.
  const downloads = useNeedsYou('activity', manages).data
  const markRead = useMarkInboxRead()

  const items = inbox.data?.pages[0]?.items ?? []
  const needs = (all.data ?? []).filter((entry) => entry.area !== 'activity')
  const fresh = toRead.data?.items ?? []
  const events = alsoHappened(items, [...needs, ...(downloads ?? []).filter((entry) => !entry.retryAt)])
  const phase = listState(inbox, items.length)
  const pending = phase === 'pending' || toRead.isPending || all.isPending

  const open = (item: InboxItem, elsewhere: boolean) => {
    if (!item.read) markRead.mutate(item.id)
    if (!elsewhere) onClose()
  }
  const read = (entry: InboxToRead, elsewhere: boolean) => {
    entry.messageIds.forEach((id) => markRead.mutate(id))
    if (!elsewhere) onClose()
  }

  if (pending) {
    return (
      <Box px="sm" pb="sm" aria-busy className="delayed-fallback">
        <VisuallyHidden>
          <Trans>Loading…</Trans>
        </VisuallyHidden>
        <SkeletonRows rows={4} height={48} gap={16} />
      </Box>
    )
  }
  if (phase === 'offline') {
    return (
      <Box px="sm" pb="sm">
        <EmptyState compact title={t`Not available offline`} />
      </Box>
    )
  }
  const nothing =
    needs.length === 0 && fresh.length === 0 && events.length === 0 && phase !== 'error' && !toRead.isError && !all.isError
  if (nothing) {
    return (
      <Box px="sm">
        <EmptyState compact mood="pleased" title={items.length === 0 ? t`No notifications yet` : t`Nothing new here`} />
      </Box>
    )
  }

  return (
    <ScrollArea.Autosize mah="min(560px, calc(100dvh - 200px))" type="auto">
      {all.isError && !all.data && (
        <Box px="sm" py="xs">
          <ListError
            title={t`Couldn't load what needs you`}
            error={all.error}
            onRetry={all.refetch}
            retrying={all.isFetching}
          />
        </Box>
      )}
      {needs.length > 0 && (
        <section aria-label={t`Needs you`}>
          <div className="header-panel-group" aria-hidden>
            <Trans>Needs you</Trans>
          </div>
          <NeedsYouShort entries={needs} actions={actions} onLeave={onClose} />
        </section>
      )}
      {toRead.isError && !toRead.data ? (
        <Box px="sm" py="xs">
          <ListError
            title={t`Couldn't load what is new to read`}
            error={toRead.error}
            onRetry={toRead.refetch}
            retrying={toRead.isFetching}
          />
        </Box>
      ) : (
        fresh.length > 0 && (
          <section aria-label={t`New to read`}>
            <div className="header-panel-group" aria-hidden>
              <Trans>New to read</Trans>
            </div>
            <NewToRead items={fresh} total={toRead.data!.total} onRead={read} onMore={onClose} />
          </section>
        )
      )}
      {phase === 'error' ? (
        <Box px="sm" py="xs">
          <ListError title={t`Couldn't load notifications`} error={inbox.error} onRetry={inbox.refetch} />
        </Box>
      ) : (
        events.length > 0 && (
          <section aria-label={t`Also happened`}>
            <div className="header-panel-group" aria-hidden>
              <Trans>Also happened</Trans>
            </div>
            {events.map((item) => (
              <EventLine key={item.id} item={item} onOpen={open} />
            ))}
          </section>
        )
      )}
    </ScrollArea.Autosize>
  )
}

/** A press that opens something in another tab leaves the panel open. */
const following = (onFollow: (elsewhere: boolean) => void) => ({
  onClick: (e: MouseEvent) => onFollow(e.ctrlKey || e.metaKey || e.shiftKey),
  onAuxClick: (e: MouseEvent) => {
    if (e.button === 1) onFollow(true)
  },
})

function NewToRead({
  items,
  total,
  onRead,
  onMore,
}: {
  items: InboxToRead[]
  total: number
  onRead: (entry: InboxToRead, elsewhere: boolean) => void
  onMore: () => void
}) {
  const { t } = useLingui()
  const places = usePhoneWidth() ? COVERS_ON_A_PHONE : COVERS
  const shown = total > places ? items.slice(0, places - 1) : items
  const more = total - shown.length
  return (
    <div className="bell-covers" style={{ '--bell-covers': places } as CSSProperties}>
      {shown.map((entry) => {
        const { seriesId, title, chapterId, count } = entry
        const label = count > 1 ? plural(count, { one: '# new', other: '# new' }) : entry.label
        return (
          <Link
            key={seriesId}
            to={`/read/${chapterId}`}
            className="bell-cover"
            aria-label={t`Read ${title}, ${label}`}
            data-tip={title}
            {...following((elsewhere) => onRead(entry, elsewhere))}
          >
            <Thumb src={entry.coverUrl} aria-hidden />
            <span className="bell-cover-title">{title}</span>
            <span className="bell-cover-label">{label}</span>
          </Link>
        )
      })}
      {more > 0 && (
        <Link to="/notifications?show=to-read" className="bell-cover-more" onClick={onMore}>
          <Trans>
            <strong>+{more}</strong> more
          </Trans>
        </Link>
      )}
    </div>
  )
}

/** One event on one line. It leads where the notification leads, or is a button that marks it read. */
function EventLine({ item, onOpen }: { item: InboxItem; onOpen: (item: InboxItem, elsewhere: boolean) => void }) {
  const news = item.seriesTitle ? item.news : null
  const line = (
    <>
      <span className="bell-event-visual">
        {item.badge ? (
          <AchievementBadge icon={item.badge.icon} tier={item.badge.tier} size="sm" />
        ) : item.coverUrl && item.level === 'info' ? (
          <Thumb src={item.coverUrl} size="sm" aria-hidden />
        ) : (
          <LevelIcon level={item.level} type={item.type} />
        )}
      </span>
      <span className="bell-event-title">
        <UnreadMark read={item.read} />
        {news ? item.seriesTitle : item.title}
      </span>
      <span className="bell-event-text">
        {news && item.from && item.to ? <StatusChange from={item.from} to={item.to} news={news} /> : (news ?? item.body)}
      </span>
      <span className="inbox-time">{relativeTime(item.createdAt, 'narrow')}</span>
    </>
  )
  const look = { className: 'bell-event', 'data-read': String(item.read) }
  return item.url ? (
    <Link {...look} to={item.url} {...following((elsewhere) => onOpen(item, elsewhere))}>
      {line}
    </Link>
  ) : (
    <UnstyledButton {...look} onClick={() => onOpen(item, false)}>
      {line}
    </UnstyledButton>
  )
}

/**
 * One notification, in the bell and on the notifications page. A link to where it leads, or a button
 * that marks it read when it leads nowhere. `elsewhere` is true when it opened in another tab.
 * News of a series starts with the series and ends with Read when there is a chapter to read; anything
 * else says its title and body.
 */
export function NotificationLine({
  item,
  time,
  metaLines,
  primary,
  onOpen,
}: {
  item: InboxItem
  time: string
  metaLines: 2 | 'all'
  /** The one filled Read of the list (`firstToRead`). */
  primary?: boolean
  onOpen: (item: InboxItem, elsewhere: boolean) => void
}) {
  if (item.seriesTitle && item.news) {
    return (
      <SeriesLine
        className="inbox-row"
        data-news
        data-read={String(item.read)}
        to={item.url ?? undefined}
        onOpen={item.url ? undefined : () => onOpen(item, false)}
        onFollow={(elsewhere) => onOpen(item, elsewhere)}
        visual={<NotificationVisual item={item} />}
        title={
          <>
            <UnreadMark read={item.read} />
            {item.seriesTitle}
          </>
        }
        meta={[item.from && item.to ? <StatusChange key="change" from={item.from} to={item.to} news={item.news} /> : item.news]}
        metaLines={metaLines}
        keep={<span className="inbox-time">{time}</span>}
        pills={item.repeatCount && item.repeatCount > 1 ? <RepeatPill count={item.repeatCount} /> : undefined}
        end={
          item.readChapterId != null ? (
            <ReadButton
              chapterId={item.readChapterId}
              seriesTitle={item.seriesTitle}
              primary={primary}
              onFollow={(elsewhere) => onOpen(item, elsewhere)}
            />
          ) : undefined
        }
      />
    )
  }
  return (
    <SeriesLine
      className="inbox-row"
      data-read={String(item.read)}
      to={item.url ?? undefined}
      onOpen={item.url ? undefined : () => onOpen(item, false)}
      onFollow={(elsewhere) => onOpen(item, elsewhere)}
      visual={<NotificationVisual item={item} />}
      title={
        <>
          <UnreadMark read={item.read} />
          {item.title}
        </>
      }
      meta={[item.body]}
      metaLines={metaLines}
      end={
        <>
          <span className="inbox-time">{time}</span>
          <RepeatPill count={item.repeatCount} />
        </>
      }
    />
  )
}

function ReadButton({
  chapterId,
  seriesTitle,
  primary,
  onFollow,
}: {
  chapterId: number
  seriesTitle: string
  primary?: boolean
  onFollow: (elsewhere: boolean) => void
}) {
  const { t } = useLingui()
  const phone = usePhoneWidth()
  const shared = {
    to: `/read/${chapterId}`,
    variant: primary ? 'filled' : 'default',
    'aria-label': t`Read ${seriesTitle}`,
    ...following(onFollow),
  }
  return phone ? (
    <ActionIcon component={Link} {...shared} size={44}>
      <IconBook size={20} />
    </ActionIcon>
  ) : (
    <Button component={Link} {...shared} size="xs" leftSection={<IconBook size={16} />}>
      <Trans context="open to read">Read</Trans>
    </Button>
  )
}

/** "ongoing", as the inbox stores it, against the names the rest of the app uses. */
const statusOf = (key: string) => seriesStatusVisual(key.charAt(0).toUpperCase() + key.slice(1))

/** Both words in their colours. A screen reader hears the sentence. */
function StatusChange({ from, to, news }: { from: string; to: string; news: string }) {
  const renderLabel = useLabel()
  const [was, now] = [statusOf(from), statusOf(to)]
  return (
    <>
      <VisuallyHidden>{news}</VisuallyHidden>
      <span className="inbox-status" aria-hidden>
        <span style={{ color: statusColor(was.color) }}>{renderLabel(was.label)}</span>
        <IconArrowRight size={12} />
        <span style={{ color: statusColor(now.color) }}>{renderLabel(now.label)}</span>
      </span>
    </>
  )
}

/** How many of a fold's series its second line names. */
const NAMED = 2

/** The line a run of small news stands behind (`foldInbox`). Pressing it opens the rows. */
export function NotificationFoldLine({
  fold,
  time,
  open,
  onToggle,
}: {
  fold: InboxFold
  time: string
  open: boolean
  onToggle: () => void
}) {
  const renderLabel = useLabel()
  const series = [...new Map(fold.items.map((item) => [item.seriesId, item])).values()]
  const count = series.length
  const more = count - NAMED
  return (
    <UnstyledButton className="inbox-fold" aria-expanded={open} onClick={onToggle}>
      <SeriesLine
        className="inbox-row"
        data-news
        data-read={String(fold.items.every((item) => item.read))}
        link={false}
        visual={
          <span className="inbox-fold-covers">
            {series.slice(0, 3).map((item) => (
              <Thumb key={item.id} src={item.coverUrl} width={24} />
            ))}
          </span>
        }
        title={
          <>
            <UnreadMark read={fold.items.every((item) => item.read)} />
            {fold.kind === 'status'
              ? plural(count, { one: '# series changed status', other: '# series changed status' })
              : fold.kind === 'sources'
                ? plural(count, { one: 'New sources for # series', other: 'New sources for # series' })
                : plural(count, { one: 'Better copies for # series', other: 'Better copies for # series' })}
          </>
        }
        meta={[
          ...series.slice(0, NAMED).map((item) => {
            const now = item.to ? statusOf(item.to) : null
            return (
              <span key={item.id}>
                {item.seriesTitle}
                {now && <span style={{ color: statusColor(now.color) }}> {renderLabel(now.label)}</span>}
              </span>
            )
          }),
          more > 0 && plural(more, { one: '# more', other: '# more' }),
        ]}
        metaLines={2}
        keep={<span className="inbox-time">{time}</span>}
        end={<IconChevronDown size={16} className="inbox-fold-chevron" />}
      />
    </UnstyledButton>
  )
}

export function NotificationFoldRows({ open, children }: { open: boolean; children: ReactNode }) {
  return (
    <Collapse expanded={open} keepMounted={false} className="inbox-fold-rows">
      {children}
    </Collapse>
  )
}

const TYPE_ICONS: Record<InboxEventType, Icon> = {
  newChapterAvailable: IconBook,
  smartDownloadQueued: IconWand,
  chapterDownloaded: IconDownload,
  downloadFailed: IconDownload,
  achievementUnlocked: IconTrophy,
  levelUp: IconTrendingUp,
  requestSubmitted: IconInbox,
  requestApproved: IconThumbUp,
  requestRejected: IconThumbDown,
  requestEdited: IconPencil,
  healthIssue: IconHeartbeat,
  updateAvailable: IconCloudDownload,
  importFinished: IconFolder,
  backupFinished: IconDatabase,
  sourceMatchFinished: IconLink,
  importListFinished: IconListCheck,
  followedCreatorRelease: IconFeather,
  chapterUpgraded: IconCircleArrowUp,
  upgradeRestoreFailed: IconRestore,
  torrentProposalPending: IconPackage,
  volumeUpgraded: IconBooks,
  accountSecurity: IconShieldLock,
  seriesStatusChanged: IconFlag,
  customSourceUpdated: IconPuzzle,
  noteReply: IconMessages,
  chapterDelisted: IconLinkOff,
  newRelatedWork: IconAffiliate,
  upscalingGpuFound: IconGraphicsCard,
  discoverWeekly: IconCalendar,
  rewindReady: IconPlayerPlay,
}

/** A warning or error shows its severity; anything else shows what kind of event it was. */
export function LevelIcon({ level, type }: { level: InboxItem['level']; type: InboxEventType }) {
  if (level === 'error') return <IconAlertTriangle size={16} color="var(--danger)" />
  if (level === 'warning') return <IconAlertTriangle size={16} color="var(--warn)" />
  // Neutral, not the accent: under a red-leaning accent a brand-coloured icon reads as an error.
  const TypeIcon = TYPE_ICONS[type] ?? IconBell
  return <TypeIcon size={16} color="var(--ink-3)" />
}

/** Unread is said by a dot and the bolder title. */
function UnreadMark({ read = false }: { read?: boolean }) {
  const { t } = useLingui()
  return (
    <>
      <span className="inbox-unread-dot" data-read={read ? 'true' : 'false'} aria-hidden />
      {!read && <VisuallyHidden>{t`Unread`} </VisuallyHidden>}
    </>
  )
}

/** How many events a stacked row stands for. Nothing for a row that happened once. */
function RepeatPill({ count }: { count?: number }) {
  if (!count || count < 2) return null
  return (
    <Badge
      size="xs"
      variant="light"
      color="var(--neutral)"
      className="inbox-repeat"
    >
      <span aria-hidden>{plural(count, { one: '×#', other: '×#' })}</span>
      <VisuallyHidden>{plural(count, { one: 'Happened # time', other: 'Happened # times' })}</VisuallyHidden>
    </Badge>
  )
}

/** A toast's title: the row's title, with the pill once repeats have folded into it. */
export function InboxToastTitle({ title, count }: { title: string; count?: number }) {
  if (!count || count < 2) return title
  return (
    <Group gap={6} wrap="nowrap" component="span">
      {title}
      <RepeatPill count={count} />
    </Group>
  )
}

/**
 * The leading visual for a notification row: the series' poster when there is one, otherwise the
 * severity icon.
 * <p>
 * A warning or error keeps its icon as a corner badge over the poster. Dropping it whenever a cover
 * exists would make "download failed" and "chapters downloaded" look identical at a glance, which is
 * the one distinction the row's colour is carrying.
 */
function NotificationVisual({ item }: { item: InboxItem }) {
  // A badge or a bare icon sits in a slot as wide as the poster, so every row's text starts at one edge.
  if (item.badge) {
    return (
      <span className="inbox-visual-slot">
        <AchievementBadge icon={item.badge.icon} tier={item.badge.tier} size="md" />
      </span>
    )
  }
  if (!item.coverUrl) {
    return (
      <span className="inbox-visual-slot">
        <LevelIcon level={item.level} type={item.type} />
      </span>
    )
  }

  return (
    <Thumb src={item.coverUrl} data-series-cover={item.seriesId ?? undefined}>
      {item.level !== 'info' && (
        <span className="inbox-cover-badge">
          <IconAlertTriangle
            size={11}
            color={item.level === 'error' ? 'var(--danger)' : 'var(--warn)'}
          />
        </span>
      )}
    </Thumb>
  )
}
