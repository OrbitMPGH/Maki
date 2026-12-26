import { ActionIcon, Box, Button, Group, Stack, Skeleton, Switch, Tabs, Text } from '@mantine/core'
import { IconBell, IconChecks, IconSettings, IconTrash, IconX } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { I18n } from '@lingui/core'
import { useMemo, useRef, useState } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import { Link } from 'react-router-dom'
import {
  visibleInboxCategories,
  useClearInbox,
  useDismissInbox,
  useInbox,
  useMarkAllInboxRead,
  useMarkInboxRead,
  useRestoreInbox,
  type InboxEventType,
  type InboxItem,
} from '../api/inbox'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { NotificationLine } from '../components/NotificationBell'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError, listState } from '../components/ui/ListState'
import { PageHeader } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { Reflow } from '../components/ui/Reflow'
import { relativeTime } from '../components/ui/time'
import { formatTime } from '../format'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { forget, useLastExit, willLeave, willReturn } from '../lib/reflow'
import { notifications } from '../lib/toast'
import { useTabFade } from '../lib/useTabSwitch'
import { Tooltip } from '../components/ui/Tooltip'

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
  const restore = useRestoreInbox()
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
  const items = useMemo(() => (wanted ? all.filter((i) => wanted.has(i.type)) : all), [all, wanted])
  const groups = groupNotifications(items, i18n)
  const unread = data?.pages[0]?.unread ?? 0
  // A category only narrows the pages loaded so far, so an empty result may still have older matches.
  const phase = listState(inbox, items.length)
  const showFeed = useLastExit(items.length)
  const olderMayMatch = category !== null && hasNextPage

  function open(item: InboxItem) {
    if (!item.read) markRead.mutate(item.id)
  }

  function remove(item: InboxItem, group: NotificationDateGroup) {
    const listed = [`inbox:${item.id}`]
    if (group.items.length === 1) listed.push(`day:${group.key}`)
    willLeave(...listed)
    dismiss.mutateAsync(item.id).then(
      () =>
        notifications.undo({
          name: item.title,
          cover: item.coverUrl,
          icon: IconBell,
          did: t`Notification removed`,
          join: {
            action: 'inbox-dismiss',
            did: (count) => plural(count, { one: '# notification removed', other: '# notifications removed' }),
          },
          onUndo: async () => {
            willReturn(`inbox:${item.id}`)
            try {
              await restore.mutateAsync(item.id)
            } catch {
              forget(`inbox:${item.id}`)
              // Past the few minutes the server keeps it, or a restart.
              throw new Error(t`Couldn't bring this notification back.`)
            }
          },
        }),
      () => forget(...listed),
    )
  }

  const tabFade = useTabFade(category ?? 'all')

  return (
    <SurfaceFrame pageStyle="operational" className="notifications-surface">
      <PageHeader
        compact
        title={t`Notifications`}
        actions={
          <>
            <Tooltip label={t`Notification settings`}>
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
        ) : phase === 'empty' && !showFeed ? (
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
              <Reflow within={feedRef} kind="row">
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
                      data-reflow={`day:${group.key}`}
                    >
                      {group.label}
                    </Text>
                    {group.items.map((item) => (
                      <Row key={item.id} item={item} onOpen={open} onDismiss={() => remove(item, group)} />
                    ))}
                  </section>
                ))}
              </Reflow>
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
        <Group key={i} className="inbox-record" gap="sm" wrap="nowrap" px="md" py="sm" mih={73}>
          <Skeleton w={32} h={48} radius="var(--radius-control)" style={{ flexShrink: 0 }} />
          <Stack gap={9} style={{ flex: 1 }}>
            <Skeleton h={12} w={width * 5} maw="80%" />
            <Skeleton h={10} w={(width - 12) * 5} maw="70%" />
          </Stack>
        </Group>
      ))}
    </Panel>
  )
}

function Row({
  item,
  onOpen,
  onDismiss,
}: {
  item: InboxItem
  onOpen: (item: InboxItem) => void
  onDismiss: () => void
}) {
  const { t } = useLingui()
  return (
    <Group
      className="inbox-record"
      data-reflow={`inbox:${item.id}`}
      data-read={item.read ? 'true' : 'false'}
      gap={0}
      wrap="nowrap"
      align="stretch"
    >
      <NotificationLine
        item={item}
        metaLines="all"
        onOpen={onOpen}
        // Under an older day's heading the day is already said, and a relative time can disagree with
        // it ("yesterday" under Monday, 34 hours on), so those rows give the clock time instead.
        time={
          new Date(item.createdAt).toDateString() === new Date().toDateString()
            ? relativeTime(item.createdAt, 'narrow')
            : formatTime(item.createdAt)
        }
      />
      <Tooltip label={t`Dismiss`}>
        <ActionIcon
          variant="subtle"
          color="var(--neutral)"
          data-reflow-focus
          aria-label={t`Dismiss notification`}
          onClick={onDismiss}
          m="sm"
        >
          <IconX size={16} />
        </ActionIcon>
      </Tooltip>
    </Group>
  )
}
