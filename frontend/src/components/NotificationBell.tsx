import { ActionIcon, Badge, Button, Box, Collapse, Group, Popover, ScrollArea, Stack, Text, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import { useState, type MouseEvent, type ReactNode } from 'react'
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
  IconTrophy,
  IconWand,
  type Icon,
} from '../lib/icons'
import { Link, useLocation, useNavigate } from 'react-router-dom'
import {
  useInbox,
  useInboxUnread,
  useMarkAllInboxRead,
  useMarkInboxRead,
  type InboxEventType,
  type InboxItem,
} from '../api/inbox'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import {
  BELL_VIEWS,
  bellViewOf,
  firstToRead,
  foldInbox,
  isFold,
  PAGE_VIEW,
  useOpenFolds,
  type BellView,
  type InboxFold,
} from '../lib/inboxFeed'
import { usePhoneWidth } from '../lib/phoneWidth'
import { CountIndicator } from './ui/CountIndicator'
import { EmptyState } from './ui/EmptyState'
import { ListError, SkeletonRows, listState } from './ui/ListState'
import { Thumb } from './ui/Thumb'
import { SeriesLine } from './ui/SeriesLine'
import { seriesStatusVisual, statusColor } from './ui/status'
import { TagChip } from './ui/TagChip'
import { AchievementBadge } from '../pages/stats/AchievementBadge'
import { relativeTime } from './ui/time'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { Tooltip } from './ui/Tooltip'

/**
 * Bell over the in-app notification inbox.
 * <p>
 * The badge count is its own query so it is live before anything opens the dropdown; the feed is
 * only fetched once the popover is opened, which keeps a page load to one small count request.
 */
export function NotificationBell({ position = 'bottom-end' }: { position?: 'bottom-end' | 'top-start' }) {
  const { t } = useLingui()
  const [opened, { toggle, close }] = useDisclosure(false)
  const navigate = useNavigate()
  // The page has no sidebar item, so the bell is what marks it as the current place.
  const onPage = useLocation().pathname.startsWith('/notifications')

  const { data: unread } = useInboxUnread()
  const inbox = useInbox(undefined, opened)
  const { data, error, refetch } = inbox
  const markRead = useMarkInboxRead()
  const markAll = useMarkAllInboxRead()

  // The bell shows a slice; the page shows the history. Only the first page is ever rendered here.
  const items = data?.pages[0]?.items ?? []
  const count = unread?.count ?? 0
  const decides = useAuth().can('Admin')
  const folds = useOpenFolds()
  const [asked, setAsked] = useState<BellView | null>(null)
  const found = new Map(BELL_VIEWS.map((v) => [v, items.filter((item) => bellViewOf(item, decides) === v)]))
  const views = BELL_VIEWS.filter((v) => found.get(v)!.length > 0)
  // The last row of a filter can go while it is on: a chapter read in another tab.
  const view = asked && views.includes(asked) ? asked : null
  const shown = view ? found.get(view)! : items
  const primary = firstToRead(shown)
  const viewLabels: Record<BellView, string> = { 'to-read': t`To read`, library: t`Library`, server: t`Server` }
  const phase = listState(inbox, items.length)

  function open(item: InboxItem, elsewhere: boolean) {
    if (!item.read) markRead.mutate(item.id)
    if (!elsewhere) close()
  }

  return (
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

      <Popover.Dropdown p={0} aria-labelledby={undefined} aria-label={t`Notifications`}>
        <Group justify="space-between" px="sm" py={8} wrap="nowrap">
          <Text fw={600} size="sm">
            <Trans>Notifications</Trans>
          </Text>
          {count > 0 && (
            <Button variant="subtle" size="compact-xs" onClick={() => markAll.mutate()}>
              <Trans>Mark all read</Trans>
            </Button>
          )}
        </Group>

        {phase === 'pending' ? (
          <Box px="sm" pb="sm" aria-busy className="delayed-fallback">
            <VisuallyHidden>
              <Trans>Loading…</Trans>
            </VisuallyHidden>
            <SkeletonRows rows={4} height={48} gap={16} />
          </Box>
        ) : phase === 'offline' ? (
          <Box px="sm" pb="sm">
            <EmptyState compact title={t`Not available offline`} />
          </Box>
        ) : phase === 'error' ? (
          <Box px="sm" pb="sm">
            <ListError title={t`Couldn't load notifications`} error={error} onRetry={refetch} />
          </Box>
        ) : phase === 'empty' ? (
          <Box px="sm">
            <EmptyState compact mood="pleased" title={t`No notifications yet`} />
          </Box>
        ) : (
          <>
            {views.length > 0 && (
              <div className="inbox-bell-chips" role="group" aria-label={t`Filter notifications`}>
                <TagChip active={view === null} onClick={() => setAsked(null)}>
                  <Trans>All</Trans>
                </TagChip>
                {views.map((v) => (
                  <TagChip key={v} active={view === v} count={found.get(v)!.length} onClick={() => setAsked(v)}>
                    {viewLabels[v]}
                  </TagChip>
                ))}
              </div>
            )}
            <ScrollArea.Autosize mah={380} type="auto">
              <Stack gap={0}>
                {foldInbox(shown).map((entry) => {
                  const line = (item: InboxItem) => (
                    <NotificationLine
                      key={item.id}
                      item={item}
                      metaLines={2}
                      time={relativeTime(item.createdAt, 'narrow')}
                      primary={item.id === primary}
                      onOpen={open}
                    />
                  )
                  if (!isFold(entry)) return line(entry)
                  const [newest] = entry.items
                  return (
                    <div key={`fold:${newest.id}`}>
                      <NotificationFoldLine
                        fold={entry}
                        time={relativeTime(newest.createdAt, 'narrow')}
                        open={folds.isOpen(entry)}
                        onToggle={() => folds.toggle(entry)}
                      />
                      <NotificationFoldRows open={folds.isOpen(entry)}>{entry.items.map(line)}</NotificationFoldRows>
                    </div>
                  )
                })}
              </Stack>
            </ScrollArea.Autosize>
          </>
        )}

        <Box px="sm" py={8} style={{ borderTop: '1px solid var(--mantine-color-default-border)' }}>
          <Button
            variant="light"
            size="xs"
            fullWidth
            onClick={() => {
              close()
              navigate(view ? `/notifications?show=${PAGE_VIEW[view]}` : '/notifications')
            }}
          >
            <Trans>Show all</Trans>
          </Button>
        </Box>
      </Popover.Dropdown>
    </Popover>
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
    onClick: (e: MouseEvent) => onFollow(e.ctrlKey || e.metaKey || e.shiftKey),
    onAuxClick: (e: MouseEvent) => {
      if (e.button === 1) onFollow(true)
    },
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
