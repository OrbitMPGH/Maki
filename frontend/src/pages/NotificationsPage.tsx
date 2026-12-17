import {
  ActionIcon,
  Box,
  Button,
  Group,
  Stack,
  Skeleton,
  Switch,
  Tabs,
  Text,
  Tooltip,
  UnstyledButton,
} from '@mantine/core'
import { IconChecks, IconSettings, IconTrash, IconX } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { I18n } from '@lingui/core'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import { Link, useNavigate } from 'react-router-dom'
import {
  visibleInboxCategories,
  useClearInbox,
  useDismissInbox,
  useInbox,
  useMarkAllInboxRead,
  useMarkInboxRead,
  type InboxEventType,
  type InboxItem,
} from '../api/inbox'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { NotificationVisual, RepeatPill, UnreadMark } from '../components/NotificationBell'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError, listState } from '../components/ui/ListState'
import { PageHeader } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { relativeTime } from '../components/ui/time'
import { formatTime } from '../format'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { reduceMotion } from '../lib/a11yPrefs'
import { DUR, pacedMs } from '../lib/motion'
import { useTabFade } from '../lib/useTabSwitch'

type NotificationDateGroup = {
  key: string
  label: string
  items: InboxItem[]
}

function notificationDateKey(createdAt: string): string {
  const date = new Date(createdAt)
  if (Number.isNaN(date.getTime())) return 'unknown'
  return `${date.getFullYear()}-${date.getMonth()}-${date.getDate()}`
}

const UNKNOWN_DATE = msg`Unknown date`
const TODAY = msg`Today`
const YESTERDAY = msg`Yesterday`

// Today / Yesterday get their own words; anything older falls back to the locale's own
// weekday-or-date formatting so we never hand-roll date math across fourteen languages.
function notificationDateLabel(createdAt: string, i18n: I18n): string {
  const date = new Date(createdAt)
  if (Number.isNaN(date.getTime())) return i18n._(UNKNOWN_DATE)

  const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
  const today = startOfDay(new Date())
  const day = startOfDay(date)
  const diffDays = Math.round((today - day) / 86_400_000)

  if (diffDays === 0) return i18n._(TODAY)
  if (diffDays === 1) return i18n._(YESTERDAY)

  const format: Intl.DateTimeFormatOptions =
    diffDays > 0 && diffDays < 7
      ? { weekday: 'long' }
      : { weekday: 'long', month: 'long', day: 'numeric', year: 'numeric' }
  return new Intl.DateTimeFormat(i18n.locale, format).format(date)
}

function groupNotifications(items: InboxItem[], i18n: I18n): NotificationDateGroup[] {
  const groups: NotificationDateGroup[] = []
  const byKey = new Map<string, NotificationDateGroup>()

  for (const item of items) {
    const key = notificationDateKey(item.createdAt)
    let group = byKey.get(key)
    if (!group) {
      group = { key, label: notificationDateLabel(item.createdAt, i18n), items: [] }
      byKey.set(key, group)
      groups.push(group)
    }
    group.items.push(item)
  }

  return groups
}

/**
 * The full notification history. The bell shows the newest few; this is where somebody goes to
 * catch up on a week away, filter down to one kind of event, or empty the lot.
 */
export default function NotificationsPage() {
  const { t, i18n } = useLingui()
  const navigate = useNavigate()
  const { can, singleUser } = useAuth()
  const renderLabel = useLabel()
  const isAdmin = can('Admin')

  const [unreadOnly, setUnreadOnly] = useState(false)
  const [category, setCategory] = useState<string | null>(null)
  // The bulk buttons act on every notification, not the filtered view, and say so while a filter is on.
  const filtered = category !== null || unreadOnly
  const [clearing, setClearing] = useState(false)

  const inbox = useInbox({ unreadOnly })
  const { data, error, refetch, fetchNextPage, hasNextPage, isFetchingNextPage } = inbox
  const markRead = useMarkInboxRead()
  const markAll = useMarkAllInboxRead()
  const dismiss = useDismissInbox()
  const clear = useClearInbox()

  const categories = visibleInboxCategories(isAdmin, singleUser)
  // A phone has no room beside the tabs, so the switch joins the header actions instead of taking a
  // row of its own above the rule.
  const phone = useMediaQuery('(max-width: 36em)') ?? false
  const unreadSwitch = (
    <Switch
      className="notifications-unread-switch"
      size="xs"
      label={t`Unread only`}
      checked={unreadOnly}
      onChange={(e) => setUnreadOnly(e.currentTarget.checked)}
    />
  )

  // Filtered client-side rather than through the endpoint's `type` parameter: a category is several
  // types, and the endpoint takes one. Paging still comes from the server, so this narrows the page
  // in hand rather than the feed — which is the honest behaviour for a "show me only downloads"
  // chip over an infinite list.
  const wanted = useMemo(
    () =>
      category ? new Set<InboxEventType>(categories.find((c) => c.id === category)?.types ?? []) : null,
    [category, categories],
  )

  const all = useMemo(() => data?.pages.flatMap((p) => p.items) ?? [], [data])
  const feedRef = useRef<HTMLDivElement>(null)
  const [leaving, setLeaving] = useState<Array<{ item: InboxItem; index: number }>>([])
  const leaveTimersRef = useRef<Map<number, number>>(new Map())

  const clearLeaving = useCallback((id: number) => {
    const timer = leaveTimersRef.current.get(id)
    if (timer !== undefined) {
      window.clearTimeout(timer)
      leaveTimersRef.current.delete(id)
    }
    setLeaving((prev) => (prev.some((entry) => entry.item.id === id) ? prev.filter((entry) => entry.item.id !== id) : prev))
  }, [])

  useEffect(() => {
    const timers = leaveTimersRef.current
    return () => {
      for (const timer of timers.values()) window.clearTimeout(timer)
      timers.clear()
    }
  }, [])

  // If a dismissed row rolls back on error, immediately cancel its exit state.
  useEffect(() => {
    if (leaving.length === 0) return
    const liveIds = new Set(all.map((i) => i.id))
    for (const entry of leaving) {
      if (liveIds.has(entry.item.id)) clearLeaving(entry.item.id)
    }
  }, [all, leaving, clearLeaving])

  const focusAdjacentNotification = useCallback((dismissingId: number) => {
    const container = feedRef.current
    if (!container) return
    const liveRows = Array.from(container.querySelectorAll<HTMLElement>('.inbox-record:not([data-leaving])'))
    const idx = liveRows.findIndex((el) => Number(el.dataset.inboxId) === dismissingId)
    if (idx === -1) return
    const nextRow = liveRows[idx + 1] ?? liveRows[idx - 1]
    nextRow?.querySelector<HTMLElement>('[data-inbox-dismiss]')?.focus()
  }, [])

  const dismissItem = useCallback(
    (item: InboxItem, index: number, button: HTMLButtonElement) => {
      if (document.activeElement === button) focusAdjacentNotification(item.id)
      if (!reduceMotion()) {
        setLeaving((prev) => (prev.some((e) => e.item.id === item.id) ? prev : [...prev, { item, index }]))
        const existing = leaveTimersRef.current.get(item.id)
        if (existing !== undefined) window.clearTimeout(existing)
        leaveTimersRef.current.set(
          item.id,
          window.setTimeout(() => clearLeaving(item.id), pacedMs(DUR.base) + 120),
        )
      }
      dismiss.mutate(item.id)
    },
    [clearLeaving, dismiss, focusAdjacentNotification],
  )

  const liveItems = useMemo(() => (wanted ? all.filter((i) => wanted.has(i.type)) : all), [all, wanted])
  const leavingIds = useMemo(() => new Set(leaving.map((e) => e.item.id)), [leaving])
  const items = useMemo(() => {
    if (leaving.length === 0) return liveItems
    const liveIds = new Set(liveItems.map((i) => i.id))
    const merged = [...liveItems]
    const pending = [...leaving]
      .filter((e) => !liveIds.has(e.item.id) && (!wanted || wanted.has(e.item.type)))
      .sort((a, b) => a.index - b.index)
    for (const entry of pending) {
      merged.splice(Math.min(entry.index, merged.length), 0, entry.item)
    }
    return merged
  }, [liveItems, leaving, wanted])
  const groups = groupNotifications(items, i18n)
  const unread = data?.pages[0]?.unread ?? 0
  // A category only narrows the pages loaded so far, so an empty result may still have older matches.
  const phase = listState(inbox, items.length)
  const olderMayMatch = category !== null && hasNextPage

  function open(item: InboxItem) {
    if (!item.read) markRead.mutate(item.id)
    if (item.url) navigate(item.url)
  }

  const tabFade = useTabFade(category ?? 'all')

  return (
    <SurfaceFrame pageStyle="operational" className="notifications-surface">
      <PageHeader
        compact
        title={t`Notifications`}
        actions={
          <>
            <Tooltip label={t`Notification settings`} withArrow>
              <ActionIcon
                component={Link}
                to="/settings?tab=preferences&s=notification-prefs"
                variant="default"
                size="input-sm"
                aria-label={t`Notification settings`}
              >
                <IconSettings size={18} />
              </ActionIcon>
            </Tooltip>
            <Button
              variant="default"
              leftSection={<IconChecks size={16} />}
              disabled={unread === 0}
              onClick={() => markAll.mutate()}
            >
              {category !== null ? <Trans>Mark everything read</Trans> : <Trans>Mark all read</Trans>}
            </Button>
            <Button
              variant="default"
              leftSection={<IconTrash size={16} />}
              disabled={all.length === 0 && !unreadOnly}
              onClick={() => setClearing(true)}
            >
              {filtered ? <Trans>Clear everything</Trans> : <Trans>Clear all</Trans>}
            </Button>
            {phone && unreadSwitch}
          </>
        }
      />

      <div className="notifications-filter-rail">
        <Tabs
          className="notifications-filter-controls"
          value={category ?? 'all'}
          onChange={(v) => setCategory(!v || v === 'all' ? null : v)}
          variant="unstyled"
          classNames={{ list: 'series-tabs', tab: 'series-tab' }}
        >
          <Tabs.List>
            <Tabs.Tab value="all">
              <Trans>All</Trans>
            </Tabs.Tab>
            {categories.map((c) => (
              <Tabs.Tab key={c.id} value={c.id}>
                {renderLabel(c.label)}
              </Tabs.Tab>
            ))}
          </Tabs.List>
        </Tabs>
        {!phone && unreadSwitch}
      </div>

      <div className="tab-panel-stage" {...tabFade}>
        {phase === 'pending' ? (
          <FeedSkeleton />
        ) : phase === 'offline' ? (
          <EmptyState compact framed title={t`Not available offline`} />
        ) : phase === 'error' ? (
          <Panel className="notifications-feed" p="md">
            <ListError title={t`Couldn't load your notifications`} error={error} onRetry={refetch} />
          </Panel>
        ) : phase === 'empty' ? (
          <EmptyState
            compact
            framed
            mood={olderMayMatch || unreadOnly || category ? 'asking' : 'pleased'}
            title={
              olderMayMatch
                ? t`None in the latest notifications`
                : unreadOnly || category
                  ? t`Nothing matches`
                  : t`No notifications yet`
            }
            description={olderMayMatch ? t`Older ones may match. Load more to look further back.` : undefined}
          />
        ) : (
          <Panel
            className="notifications-feed filter-results"
            p={0}
            data-stale={inbox.isPlaceholderData || undefined}
            aria-busy={inbox.isPlaceholderData || undefined}
          >
            <Stack ref={feedRef} gap={0}>
              {groups.map((group) => (
                <section
                  className="notification-date-group"
                  key={group.key}
                  aria-labelledby={`notification-date-${group.key}`}
                >
                  <Text
                    className="notification-date-label"
                    component="h2"
                    id={`notification-date-${group.key}`}
                  >
                    {group.label}
                  </Text>
                  {group.items.map((item) => {
                    const isLeaving = leavingIds.has(item.id)
                    const liveIndex = liveItems.findIndex((i) => i.id === item.id)
                    return (
                      <Row
                        key={item.id}
                        item={item}
                        leaving={isLeaving}
                        onLeaveEnd={() => clearLeaving(item.id)}
                        onOpen={open}
                        onDismiss={(button) => dismissItem(item, liveIndex < 0 ? 0 : liveIndex, button)}
                      />
                    )
                  })}
                </section>
              ))}
            </Stack>
          </Panel>
        )}

        {hasNextPage && (
          <Group justify="center" mt="md">
            <Button variant="subtle" size="xs" loading={isFetchingNextPage} onClick={() => void fetchNextPage()}>
              <Trans>Load more</Trans>
            </Button>
          </Group>
        )}
      </div>

      <ConfirmDialog
        opened={clearing}
        onClose={() => setClearing(false)}
        title={<Trans>Clear all notifications?</Trans>}
        confirmLabel={<Trans>Clear all</Trans>}
        loading={clear.isPending}
        onConfirm={() => clear.mutate(undefined, { onSuccess: () => setClearing(false) })}
      >
        <Trans>Every notification goes, read and unread. This can't be undone.</Trans>
      </ConfirmDialog>
    </SurfaceFrame>
  )
}

function FeedSkeleton() {
  return (
    <Panel className="notifications-feed" p={0} aria-hidden>
      <Box px="md" pt="md" pb={10}>
        <Skeleton h={10} w={72} />
      </Box>
      {[64, 48, 72, 56, 44, 60].map((width, i) => (
        <Group key={i} className="inbox-record" gap="sm" wrap="nowrap" align="flex-start" px="md" py="sm" mih={87}>
          <Skeleton w={36} h={54} radius="xs" mt={2} style={{ flexShrink: 0 }} />
          <Stack gap={7} style={{ flex: 1 }} pt={3}>
            <Skeleton h={12} w={width * 5} maw="80%" />
            <Skeleton h={10} w={(width - 12) * 5} maw="70%" />
            <Skeleton h={8} w={52} />
          </Stack>
        </Group>
      ))}
    </Panel>
  )
}

function Row({
  item,
  leaving,
  onLeaveEnd,
  onOpen,
  onDismiss,
}: {
  item: InboxItem
  leaving: boolean
  onLeaveEnd: () => void
  onOpen: (item: InboxItem) => void
  onDismiss: (button: HTMLButtonElement) => void
}) {
  const { t } = useLingui()
  return (
    <Group
      className="inbox-record"
      data-inbox-id={item.id}
      data-read={item.read ? 'true' : 'false'}
      data-leaving={leaving || undefined}
      aria-hidden={leaving || undefined}
      inert={leaving || undefined}
      onAnimationEnd={
        leaving
          ? (e) => {
              if (e.target === e.currentTarget) onLeaveEnd()
            }
          : undefined
      }
      gap={0}
      wrap="nowrap"
      align="stretch"
    >
      <UnstyledButton
        onClick={() => onOpen(item)}
        px="md"
        py="sm"
        style={{ flex: 1, minWidth: 0 }}
        className="inbox-row"
        disabled={leaving}
      >
        <Group gap="sm" wrap="nowrap" align="flex-start">
          {/* A fixed slot, so a row with a level icon starts its text where a row with a cover does. */}
          <Box mt={2} w={36} style={{ flexShrink: 0, display: 'flex', justifyContent: 'center' }}>
            <NotificationVisual item={item} size={34} />
          </Box>
          <Stack gap={2} style={{ minWidth: 0 }}>
            <Group gap={6} wrap="nowrap" align="baseline">
              <Text size="sm" fw={item.read ? 500 : 650} style={{ minWidth: 0 }}>
                <UnreadMark read={item.read} />
                {item.title}
              </Text>
              <RepeatPill count={item.repeatCount} />
            </Group>
            <Text size="xs" c="var(--ink-3)">
              {item.body}
            </Text>
            <Text fz="var(--type-micro)" lh={1.5} c="var(--ink-4)">
              {/* Under an older day's heading the day is already said, and a relative time can
                  disagree with it ("yesterday" under Monday, 34 hours on), so those rows give the
                  clock time instead. */}
              {new Date(item.createdAt).toDateString() === new Date().toDateString()
                ? relativeTime(item.createdAt, 'narrow')
                : formatTime(item.createdAt)}
            </Text>
          </Stack>
        </Group>
      </UnstyledButton>
      <Tooltip label={t`Dismiss`} withArrow>
        <ActionIcon
          variant="subtle"
          color="var(--neutral)"
          data-inbox-dismiss=""
          disabled={leaving}
          aria-label={t`Dismiss notification`}
          onClick={(e) => onDismiss(e.currentTarget)}
          m="sm"
        >
          <IconX size={16} />
        </ActionIcon>
      </Tooltip>
    </Group>
  )
}
