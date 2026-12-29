import { ActionIcon, Box, Button, Group, Stack, Skeleton, Switch, Tabs, Text } from '@mantine/core'
import { IconBell, IconChecks, IconSettings, IconTrash, IconX } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { I18n } from '@lingui/core'
import { useMemo, useRef, useState, type ReactNode } from 'react'
import { useSearchParams } from 'react-router-dom'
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
import { NotificationFoldLine, NotificationFoldRows, NotificationLine } from '../components/NotificationBell'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { Menu } from '../components/ui/Menu'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError, listState } from '../components/ui/ListState'
import { OverflowButton } from '../components/ui/OverflowButton'
import { NeedsYouGroup } from '../components/needsYou/NeedsYouGroup'
import { PageBar } from '../components/ui/PageBar'
import { HeaderActionButton, PageHeader, type HeaderAction } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { Reflow } from '../components/ui/Reflow'
import { relativeTime } from '../components/ui/time'
import { formatNumber, formatTime } from '../format'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { TabStage } from '../components/ui/TabStage'
import { SwipeRow } from '../components/ui/SwipeRow'
import { TagChip } from '../components/ui/TagChip'
import { firstToRead, foldInbox, inboxDay, isFold, looseTail, useOpenFolds, type InboxFold } from '../lib/inboxFeed'
import { formatList } from '../lib/listFormat'
import { forget, useLastExit, willLeave, willReturn } from '../lib/reflow'
import { usePhoneWidth } from '../lib/phoneWidth'
import { notifications } from '../lib/toast'
import { useTabPress } from '../lib/tabStage'
import { Tooltip } from '../components/ui/Tooltip'

type NotificationDateGroup = {
  key: string
  label: string
  items: InboxItem[]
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
    const key = inboxDay(item.createdAt)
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

/** Beside the categories: rows with a chapter that can be read now. */
const TO_READ = 'to-read'

// Under an older day's heading the day is already said, and a relative time can disagree with
// it ("yesterday" under Monday, 34 hours on), so those rows give the clock time instead.
const rowTime = (createdAt: string) =>
  new Date(createdAt).toDateString() === new Date().toDateString() ? relativeTime(createdAt, 'narrow') : formatTime(createdAt)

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
  // The bulk buttons act on every notification, not the filtered view, and say so while a filter is on.
  const [clearing, setClearing] = useState(false)

  const inbox = useInbox({ unreadOnly })
  const { data, error, refetch, fetchNextPage, hasNextPage, isFetchingNextPage } = inbox
  const markRead = useMarkInboxRead()
  const markAll = useMarkAllInboxRead()
  const dismiss = useDismissInbox()
  const restore = useRestoreInbox()
  const clear = useClearInbox()

  const categories = visibleInboxCategories(isAdmin, singleUser)
  // In the address, so the bell can open the page with the filter it had on.
  const [params, setParams] = useSearchParams()
  const show = params.get('show')
  const category = show === TO_READ || categories.some((c) => c.id === show) ? show : null
  const setCategory = (value: string | null) =>
    setParams(
      (now) => {
        const next = new URLSearchParams(now)
        if (value) next.set('show', value)
        else next.delete('show')
        return next
      },
      { replace: true },
    )
  const filtered = category !== null || unreadOnly
  const phone = usePhoneWidth()
  const filterRail = useRef<HTMLDivElement>(null)
  const stage = useRef<HTMLDivElement>(null)

  // Filtered client-side rather than through the endpoint's `type` parameter: a category is several
  // types, and the endpoint takes one. Paging still comes from the server, so this narrows the page
  // in hand rather than the feed — which is the honest behaviour for a "show me only downloads"
  // chip over an infinite list.
  const wanted = useMemo(
    () =>
      category && category !== TO_READ
        ? new Set<InboxEventType>(categories.find((c) => c.id === category)?.types ?? [])
        : null,
    [category, categories],
  )

  const all = useMemo(() => data?.pages.flatMap((p) => p.items) ?? [], [data])
  const items = useMemo(
    () =>
      category === TO_READ
        ? all.filter((i) => i.readChapterId != null)
        : wanted
          ? all.filter((i) => wanted.has(i.type))
          : all,
    [all, category, wanted],
  )
  const toRead = all.filter((i) => i.readChapterId != null).length
  const primary = firstToRead(items)
  const folds = useOpenFolds()
  const groups = groupNotifications(items, i18n)
  const unread = data?.pages[0]?.unread ?? 0
  // A category only narrows the pages loaded so far, so an empty result may still have older matches.
  const phase = listState(inbox, items.length)
  const showFeed = useLastExit(items.length)
  const olderMayMatch = category !== null && hasNextPage

  function open(item: InboxItem) {
    if (!item.read) markRead.mutate(item.id)
  }

  /** Answers whether it went. A failure has its toast already. */
  function remove(item: InboxItem, group: NotificationDateGroup): Promise<boolean> {
    const listed = [`inbox:${item.id}`]
    if (group.items.length === 1) listed.push(`day:${group.key}`)
    willLeave(...listed)
    return dismiss.mutateAsync(item.id).then(
      () => {
        notifications.undo({
          name: item.seriesTitle ?? item.title,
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
              // Past the day the server keeps it, or a restart.
              throw new Error(t`Couldn't bring this notification back.`)
            }
          },
        })
        return true
      },
      () => {
        forget(...listed)
        return false
      },
    )
  }

  /** The rows of a fold go together and come back together. */
  function removeFold(fold: InboxFold, group: NotificationDateGroup): Promise<boolean> {
    const head = foldId(fold)
    const listed = [head, ...fold.items.map((item) => `inbox:${item.id}`)]
    if (group.items.length === fold.items.length) listed.push(`day:${group.key}`)
    willLeave(...listed)
    return Promise.allSettled(fold.items.map((item) => dismiss.mutateAsync(item.id))).then((results) => {
      let gone = fold.items.filter((_, i) => results[i].status === 'fulfilled')
      const all = gone.length === fold.items.length
      if (!all) forget(...listed)
      if (gone.length === 0) return false
      // One undo for all of them, or they would come back one by one and close into the fold halfway.
      notifications.undo({
        name: formatList([...new Set(gone.map((item) => item.seriesTitle ?? item.title))]),
        covers: gone.slice(0, 3).map((item) => item.coverUrl),
        icon: IconBell,
        did: plural(gone.length, { one: '# notification removed', other: '# notifications removed' }),
        onUndo: async () => {
          const returning = [head, ...gone.map((item) => `inbox:${item.id}`)]
          willReturn(...returning)
          const back = await Promise.allSettled(gone.map((item) => restore.mutateAsync(item.id)))
          gone = gone.filter((_, i) => back[i].status === 'rejected')
          if (gone.length === 0) return
          forget(...returning)
          throw new Error(
            plural(gone.length, {
              one: "Couldn't bring # notification back.",
              other: "Couldn't bring # notifications back.",
            }),
          )
        },
      })
      return all
    })
  }

  function loadMore() {
    // Rows in sight must not close into a fold because the next page completes it.
    folds.keepOpen(looseTail(items))
    void fetchNextPage()
  }

  const [marked, press] = useTabPress(category ?? 'all')
  const changeCategory = (value: string | null) =>
    press(value ?? 'all', () => setCategory(!value || value === 'all' ? null : value))
  const markAllAction: HeaderAction = {
    id: 'read',
    label: category !== null ? t`Mark everything read` : t`Mark all read`,
    icon: IconChecks,
    phone: 'icon',
    disabled: unread === 0,
    onClick: () => markAll.mutate(),
  }
  const unreadChip = (
    <TagChip active={unreadOnly} count={unread > 0 ? unread : undefined} onClick={() => setUnreadOnly((on) => !on)}>
      <Trans>Unread</Trans>
    </TagChip>
  )

  return (
    <SurfaceFrame pageStyle="operational" className="notifications-surface" data-page-bar="wide">
      <PageBar
        title={t`Notifications`}
        tabs={[
          { value: 'all', label: t`All` },
          { value: TO_READ, label: t`To read`, count: toRead > 0 ? toRead : undefined },
          ...categories.map((c) => ({ value: c.id, label: renderLabel(c.label) })),
        ]}
        value={marked}
        onChange={changeCategory}
        watch={filterRail}
        content={stage}
        actions={
          <>
            {unreadChip}
            <HeaderActionButton action={markAllAction} size="xs" />
          </>
        }
      />
      <PageHeader
        compact
        title={t`Notifications`}
        items={[
          {
            id: 'settings',
            label: t`Notification settings`,
            icon: IconSettings,
            to: '/settings?tab=preferences&s=notification-prefs',
            wide: 'icon',
          },
          markAllAction,
          {
            id: 'clear',
            label: filtered ? t`Clear everything` : t`Clear all`,
            icon: IconTrash,
            danger: true,
            disabled: all.length === 0 && !unreadOnly,
            onClick: () => setClearing(true),
          },
        ]}
      />

      <NeedsYouGroup area="all" />

      {phone ? (
        <div className="chip-strip notifications-chips" role="group" aria-label={t`Filter notifications`}>
          <TagChip
            active={!filtered}
            onClick={() => {
              setCategory(null)
              setUnreadOnly(false)
            }}
          >
            <Trans>All</Trans>
          </TagChip>
          {unreadChip}
          <TagChip
            active={category === TO_READ}
            count={toRead > 0 ? toRead : undefined}
            onClick={() => setCategory(category === TO_READ ? null : TO_READ)}
          >
            <Trans>To read</Trans>
          </TagChip>
          {categories.map((c) => (
            <TagChip key={c.id} active={category === c.id} onClick={() => setCategory(category === c.id ? null : c.id)}>
              {renderLabel(c.label)}
            </TagChip>
          ))}
        </div>
      ) : (
        <div className="notifications-filter-rail" ref={filterRail}>
          <Tabs
            className="notifications-filter-controls"
            value={marked}
            onChange={changeCategory}
            variant="unstyled"
            classNames={{ list: 'series-tabs', tab: 'series-tab' }}
          >
            <Tabs.List>
              <Tabs.Tab value="all">
                <Trans>All</Trans>
              </Tabs.Tab>
              <Tabs.Tab value={TO_READ}>
                <Trans>To read</Trans>
                {toRead > 0 && <span className="series-tab-count tnum">{formatNumber(toRead)}</span>}
              </Tabs.Tab>
              {categories.map((c) => (
                <Tabs.Tab key={c.id} value={c.id}>
                  {renderLabel(c.label)}
                </Tabs.Tab>
              ))}
            </Tabs.List>
          </Tabs>
          <Switch
            className="notifications-unread-switch"
            size="xs"
            label={t`Unread only`}
            checked={unreadOnly}
            onChange={(e) => setUnreadOnly(e.currentTarget.checked)}
          />
        </div>
      )}

      <TabStage value={category ?? 'all'} ref={stage}>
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
            <Feed>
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
                  {foldInbox(group.items).map((entry) => {
                    const row = (item: InboxItem) => (
                      <Row
                        key={item.id}
                        item={item}
                        phone={phone}
                        primary={item.id === primary}
                        onOpen={open}
                        onDismiss={() => remove(item, group)}
                      />
                    )
                    return isFold(entry) ? (
                      <FoldRow
                        key={foldId(entry)}
                        fold={entry}
                        phone={phone}
                        open={folds.isOpen(entry)}
                        onToggle={() => folds.toggle(entry)}
                        onDismiss={() => removeFold(entry, group)}
                      >
                        {entry.items.map(row)}
                      </FoldRow>
                    ) : (
                      row(entry)
                    )
                  })}
                </section>
              ))}
            </Feed>
          </Panel>
        )}

        {hasNextPage && (
          <Group justify="center" mt="md">
            <Button variant="subtle" size="xs" loading={isFetchingNextPage} onClick={loadMore}>
              <Trans>Load more</Trans>
            </Button>
          </Group>
        )}
      </TabStage>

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

/** Each tab's list has its own, since two of them stand on the page while one takes over from the other. */
function Feed({ children }: { children: ReactNode }) {
  const list = useRef<HTMLDivElement>(null)
  return (
    <Stack ref={list} gap={0}>
      <Reflow within={list} kind="row">
        {children}
      </Reflow>
    </Stack>
  )
}

function FeedSkeleton() {
  return (
    <Panel className="notifications-feed" p={0} aria-hidden>
      <Box px="md" pt="md" pb={10}>
        <Skeleton h={10} w={72} />
      </Box>
      {[64, 48, 72, 56, 44, 60].map((width, i) => (
        <Group key={i} className="inbox-record" gap="sm" wrap="nowrap" px="md" py={8} mih={65}>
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

const foldId = (fold: InboxFold) => `fold:${fold.items[0].id}`

function Row({
  item,
  phone,
  primary,
  onOpen,
  onDismiss,
}: {
  item: InboxItem
  phone: boolean
  primary: boolean
  onOpen: (item: InboxItem) => void
  onDismiss: () => Promise<boolean>
}) {
  const { t } = useLingui()
  return (
    <DismissRow
      reflowId={`inbox:${item.id}`}
      read={item.read}
      name={item.seriesTitle ?? item.title}
      label={t`Dismiss notification`}
      phone={phone}
      onDismiss={onDismiss}
    >
      <NotificationLine
        item={item}
        metaLines="all"
        primary={primary}
        onOpen={onOpen}
        time={rowTime(item.createdAt)}
      />
    </DismissRow>
  )
}

/** One line for a run of small news. Dismissing it takes all of them. */
function FoldRow({
  fold,
  phone,
  open,
  onToggle,
  onDismiss,
  children,
}: {
  fold: InboxFold
  phone: boolean
  open: boolean
  onToggle: () => void
  onDismiss: () => Promise<boolean>
  children: ReactNode
}) {
  const count = fold.items.length
  const name = plural(count, { one: '# notification', other: '# notifications' })
  return (
    <div className="inbox-fold-group">
      <DismissRow
        reflowId={foldId(fold)}
        read={fold.items.every((item) => item.read)}
        name={name}
        label={plural(count, { one: 'Dismiss # notification', other: 'Dismiss # notifications' })}
        phone={phone}
        onDismiss={onDismiss}
      >
        <NotificationFoldLine fold={fold} time={rowTime(fold.items[0].createdAt)} open={open} onToggle={onToggle} />
      </DismissRow>
      <NotificationFoldRows open={open}>{children}</NotificationFoldRows>
    </div>
  )
}

/** A row of the feed with its three ways out: a swipe, the menu of a phone, the button of a wide window. */
function DismissRow({
  reflowId,
  read,
  name,
  label,
  phone,
  onDismiss,
  children,
}: {
  reflowId: string
  read: boolean
  name: string
  label: string
  phone: boolean
  onDismiss: () => Promise<boolean>
  children: ReactNode
}) {
  const { t } = useLingui()
  const more = useRef<HTMLButtonElement>(null)
  return (
    <SwipeRow
      className="inbox-record"
      data-reflow={reflowId}
      data-read={read ? 'true' : 'false'}
      behind={
        <>
          <IconX size={16} />
          <Trans>Dismiss</Trans>
        </>
      }
      onSwipe={onDismiss}
    >
      {children}
      {phone ? (
        <Menu position="bottom-end" withinPortal sheetTitle={name}>
          <Menu.Target>
            <OverflowButton
              ref={more}
              className="inbox-more"
              data-reflow-focus
              size={36}
              aria-label={t`More actions for ${name}`}
            />
          </Menu.Target>
          <Menu.Dropdown>
            <Menu.Item
              leftSection={<IconX size={16} />}
              onClick={() => {
                // Back in the row before it goes, so the focus moves on to the next one.
                more.current?.focus({ preventScroll: true })
                void onDismiss()
              }}
            >
              <Trans>Dismiss</Trans>
            </Menu.Item>
          </Menu.Dropdown>
        </Menu>
      ) : (
        <Tooltip label={t`Dismiss`}>
          <ActionIcon
            variant="subtle"
            color="var(--neutral)"
            data-reflow-focus
            aria-label={label}
            onClick={() => void onDismiss()}
            m="sm"
          >
            <IconX size={16} />
          </ActionIcon>
        </Tooltip>
      )}
    </SwipeRow>
  )
}
