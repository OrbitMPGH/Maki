import { ActionIcon, Badge, Button, Box, Group, Popover, ScrollArea, Stack, Text, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import {
  IconAffiliate, IconGraphicsCard, IconCalendar, IconAlertTriangle, IconBell, IconBook, IconBooks, IconCircleArrowUp, IconCloudDownload,
  IconDatabase, IconDownload, IconFeather, IconFlag, IconFolder, IconHeartbeat, IconInbox, IconLink, IconLinkOff, IconListCheck,
  IconPackage, IconPencil, IconMessages, IconPuzzle, IconRestore, IconShieldLock, IconThumbDown, IconThumbUp, IconTrendingUp, IconTrophy,
  IconWand, type Icon,
} from '../lib/icons'
import { useLocation, useNavigate } from 'react-router-dom'
import { useInbox, useInboxUnread, useMarkAllInboxRead, useMarkInboxRead, type InboxEventType, type InboxItem } from '../api/inbox'
import { CountIndicator } from './ui/CountIndicator'
import { EmptyState } from './ui/EmptyState'
import { ListError, SkeletonRows, listState } from './ui/ListState'
import { Thumb } from './ui/Thumb'
import { AchievementBadge } from '../pages/stats/AchievementBadge'
import { relativeTime } from './ui/time'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { Tooltip } from './ui/Tooltip'

export function NotificationBell({ position = 'bottom-end' }: { position?: 'bottom-end' | 'top-start' }) {
  const { t } = useLingui()
  const [opened, { toggle, close }] = useDisclosure(false)
  const navigate = useNavigate()
  const onPage = useLocation().pathname.startsWith('/notifications')
  const { data: unread } = useInboxUnread()
  const inbox = useInbox(undefined, opened)
  const { data, error, refetch } = inbox
  const markRead = useMarkInboxRead()
  const markAll = useMarkAllInboxRead()
  const items = data?.pages[0]?.items ?? []
  const count = unread?.count ?? 0
  const phase = listState(inbox, items.length)
  function open(item: InboxItem) {
    if (!item.read) markRead.mutate(item.id)
    close()
    if (item.url) navigate(item.url)
  }
  return (
    <Popover width={380} position={position} withArrow shadow="md" floatingStrategy="fixed" opened={opened} onChange={toggle}>
      <Popover.Target>
        <Tooltip label={count > 0 ? plural(count, { one: '# unread', other: '# unread' }) : t`Notifications`} disabled={opened}>
          <CountIndicator count={count}>
            <ActionIcon
              variant="subtle" color="var(--neutral)" className="notification-bell" data-active={onPage || undefined}
              aria-label={ count > 0 ? plural(count, { one: 'Notifications, # unread', other: 'Notifications, # unread' }) : t`Notifications` } onClick={toggle}
            >
              <IconBell size={19} />
            </ActionIcon>
          </CountIndicator>
        </Tooltip>
      </Popover.Target>
      <Popover.Dropdown p={0} aria-labelledby={undefined} aria-label={t`Notifications`}>
        <Group justify="space-between" px="sm" py={8} wrap="nowrap">
          <Text fw={650} size="sm"><Trans>Notifications</Trans></Text>
          {count > 0 && (<Button variant="subtle" size="compact-xs" onClick={() => markAll.mutate()}><Trans>Mark all read</Trans></Button>)}
        </Group>
        {phase === 'pending' ? (
          <Box px="sm" pb="sm" aria-busy className="delayed-fallback"><VisuallyHidden><Trans>Loading…</Trans></VisuallyHidden><SkeletonRows rows={4} height={44} gap={6} /></Box>
        ) : phase === 'offline' ? (<Box px="sm" pb="sm"><EmptyState compact title={t`Not available offline`} /></Box>) : phase === 'error' ? (<Box px="sm" pb="sm"><ListError title={t`Couldn't load notifications`} error={error} onRetry={refetch} /></Box>) : phase === 'empty' ? (<Box px="sm"><EmptyState compact mood="pleased" title={t`No notifications yet`} /></Box>) : (
          <ScrollArea.Autosize mah={380} type="auto"><Stack gap={0}> {items.map((item) => (<NotificationRow key={item.id} item={item} onOpen={open} />))} </Stack></ScrollArea.Autosize>
        )}
        <Box px="sm" py={8} style={{ borderTop: '1px solid var(--mantine-color-default-border)' }}>
          <Button variant="light" size="xs" fullWidth onClick={() => { close(); navigate('/notifications') }}>
            <Trans>See all notifications</Trans>
          </Button>
        </Box>
      </Popover.Dropdown>
    </Popover>
  )
}

function NotificationRow({ item, onOpen }:  { item: InboxItem; onOpen: (item: InboxItem) => void }) {
  return (
    <UnstyledButton onClick={() => onOpen(item)} px="sm" py={8} className="inbox-row" data-read={String(item.read)}>
      <Group gap="xs" wrap="nowrap" align="flex-start">
        <Box mt={2}> <NotificationVisual item={item} size={26} /> </Box>
        <Stack gap={2} style={{ minWidth: 0 }}>
          <Group gap={6} wrap="nowrap">
            <Text size="xs" fw={item.read ? 500 : 650} lineClamp={1} style={{ minWidth: 0 }}><UnreadMark read={item.read} />{item.title}</Text>
            <RepeatPill count={item.repeatCount} />
          </Group>
          <Text size="xs" c="var(--ink-3)" lineClamp={2}> {item.body} </Text>
          <Text fz="var(--type-micro)" lh={1.5} c="var(--ink-4)"> {relativeTime(item.createdAt, 'narrow')} </Text>
        </Stack>
      </Group>
    </UnstyledButton>
  )
}
const TYPE_ICONS: Record<InboxEventType, Icon> = {
  newChapterAvailable: IconBook, smartDownloadQueued: IconWand, chapterDownloaded: IconDownload, downloadFailed: IconDownload, achievementUnlocked: IconTrophy,
  levelUp: IconTrendingUp, requestSubmitted: IconInbox, requestApproved: IconThumbUp, requestRejected: IconThumbDown, requestEdited: IconPencil, healthIssue: IconHeartbeat,
  updateAvailable: IconCloudDownload, importFinished: IconFolder, backupFinished: IconDatabase, sourceMatchFinished: IconLink, importListFinished: IconListCheck,
  followedCreatorRelease: IconFeather, chapterUpgraded: IconCircleArrowUp, upgradeRestoreFailed: IconRestore, torrentProposalPending: IconPackage, volumeUpgraded: IconBooks,
  accountSecurity: IconShieldLock, seriesStatusChanged: IconFlag, customSourceUpdated: IconPuzzle, noteReply: IconMessages, chapterDelisted: IconLinkOff,
  newRelatedWork: IconAffiliate, upscalingGpuFound: IconGraphicsCard, discoverWeekly: IconCalendar,
}

export function LevelIcon({ level, type }: { level: InboxItem['level']; type: InboxEventType }) {
  if (level === 'error') return <IconAlertTriangle size={16} color="var(--danger)" />
  if (level === 'warning') return <IconAlertTriangle size={16} color="var(--warn)" />
  const TypeIcon = TYPE_ICONS[type] ?? IconBell
  return <TypeIcon size={16} color="var(--ink-3)" />
}

export function UnreadMark({ read = false }: { read?: boolean }) {
  const { t } = useLingui()
  return <> <span className="inbox-unread-dot" data-read={read ? 'true' : 'false'} aria-hidden /> {!read && <VisuallyHidden>{t`Unread`} </VisuallyHidden>} </>
}

export function RepeatPill({ count }: { count?: number }) {
  if (!count || count < 2) return null
  return (
    <Badge size="xs" variant="light" color="var(--neutral)" className="inbox-repeat">
      <span aria-hidden>{plural(count, { one: '×#', other: '×#' })}</span>
      <VisuallyHidden>{plural(count, { one: 'Happened # time', other: 'Happened # times' })}</VisuallyHidden>
    </Badge>
  )
}

export function InboxToastTitle({ title, count }: { title: string; count?: number }) {
  if (!count || count < 2) return title
  return <Group gap={6} wrap="nowrap" component="span"> {title} <RepeatPill count={count} /> </Group>
}

export function NotificationVisual({ item, size }: { item: InboxItem; size: number }) {
  const thumbSize = size < 30 ? 'sm' : 'md'
  if (item.badge) { return <span className="inbox-visual-slot" data-size={thumbSize}> <AchievementBadge icon={item.badge.icon} tier={item.badge.tier} size={thumbSize} /> </span> }
  if (!item.coverUrl) { return <span className="inbox-visual-slot" data-size={thumbSize}> <LevelIcon level={item.level} type={item.type} /> </span> }
  return (
    <Thumb src={item.coverUrl} size={thumbSize}>
      {item.level !== 'info' && (<span className="inbox-cover-badge"><IconAlertTriangle size={11} color={item.level === 'error' ? 'var(--danger)' : 'var(--warn)'} /></span>)}
    </Thumb>
  )
}
