import { useMemo, useRef, useState, type ComponentType, type CSSProperties } from 'react'
import {
  Badge,
  Button,
  Group,
  MultiSelect,
  NumberInput,
  PasswordInput,
  Select,
  Skeleton,
  Stack,
  Switch,
  Text,
  TextInput,
} from '@mantine/core'
import {
  IconBell,
  IconBellPlus,
  IconBellRinging,
  IconBrandDiscord,
  IconBrandSlack,
  IconBrandTelegram,
  IconBroadcast,
  IconDeviceMobileMessage,
  IconServer,
  IconTrash,
  IconWebhook,
} from '../lib/icons'
import { notifications as toast } from '../lib/toast'
import {
  useCreateNotification,
  useDeleteNotification,
  useNotificationProviders,
  useNotifications,
  useTags,
  useTestNotification,
  useUpdateNotification,
} from '../api/hooks'
import type {
  NotificationDto,
  NotificationFieldDescriptor,
  NotificationProviderDescriptor,
  NotificationRequest,
  NotificationType,
  TagDto,
} from '../api/types'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { SettingsSection } from '../pages/settings/SettingsSection'
import { SettingsRow, SettingsRows, SettingsRowsBlock, type RowStatus } from './settings/SettingsRow'
import { EmptyState } from './ui/EmptyState'
import { Modal } from './ui/Modal'
import { ListError, listState } from './ui/ListState'
import { ConfirmDialog } from './ui/ConfirmDialog'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'
import { TagChip, TagChips } from './ui/TagChip'
import { useLabel } from '../i18n-context'
import { useAuth } from '../auth/AuthProvider'
import { formatDateTime, formatRecentDate, formatTime } from '../format'
import { useReportUnsaved } from './settings/SaveButton'

interface EventField {
  key: keyof NotificationRequest['events']
  label: MessageDescriptor
  description?: MessageDescriptor
}

const EVENT_GROUPS: { title: MessageDescriptor; fields: EventField[]; multiUserOnly?: boolean }[] = [
  {
    title: msg`Downloads`,
    fields: [
      { key: 'chapterDownloaded', label: msg`Chapter downloaded` },
      { key: 'downloadFailed', label: msg`Download failed` },
      { key: 'newChapterAvailable', label: msg`New chapter available` },
      { key: 'importCompleted', label: msg`Import completed` },
    ],
  },
  {
    title: msg`Library`,
    fields: [
      { key: 'seriesAdded', label: msg`Series added` },
      { key: 'seriesRemoved', label: msg`Series removed` },
      {
        key: 'seriesArchived',
        label: msg`Series archived`,
      },
      { key: 'manualMatchNeeded', label: msg`Manual match needed` },
      { key: 'seriesStatusChanged', label: msg`Series status changed` },
    ],
  },
  {
    title: msg`Requests`,
    fields: [
      { key: 'requestSubmitted', label: msg`Request submitted` },
      { key: 'requestResolved', label: msg`Request resolved` },
    ],
    multiUserOnly: true,
  },
  {
    title: msg`System`,
    fields: [
      { key: 'healthIssue', label: msg`Health issue` },
      { key: 'updateAvailable', label: msg`Update available` },
    ],
  },
]

/**
 * Product names are never translated; "Webhook" is a generic connector kind and is. Descriptors
 * rather than plain strings because the module evaluates once and would freeze the language.
 */
const TYPE_LABELS: Record<NotificationType, MessageDescriptor | string> = {
  Discord: 'Discord',
  Webhook: msg`Webhook`,
  Telegram: 'Telegram',
  Notifiarr: 'Notifiarr',
  Ntfy: 'ntfy',
  Gotify: 'Gotify',
  Pushover: 'Pushover',
  Apprise: 'Apprise',
  SlackWebhook: 'Slack / Mattermost',
}

const TYPE_STYLE: Record<NotificationType, { icon: ComponentType<{ size?: number }>; color: string }> = {
  Discord: { icon: IconBrandDiscord, color: 'var(--info)' },
  Webhook: { icon: IconWebhook, color: 'var(--neutral)' },
  Telegram: { icon: IconBrandTelegram, color: '#229ED9' },
  Notifiarr: { icon: IconBroadcast, color: '#9b59b6' },
  Ntfy: { icon: IconBellRinging, color: '#317f6f' },
  Gotify: { icon: IconServer, color: '#4b8dd9' },
  Pushover: { icon: IconDeviceMobileMessage, color: '#249DF1' },
  Apprise: { icon: IconBell, color: '#f39c12' },
  SlackWebhook: { icon: IconBrandSlack, color: '#E01E5A' },
}

const FALLBACK_STYLE = { icon: IconBell, color: 'var(--neutral)' }

// The server may know a type this build does not, so both lookups fall back rather than trust the union.
const typeStyle = (type: NotificationType) => TYPE_STYLE[type] ?? FALLBACK_STYLE
const typeLabel = (type: NotificationType): MessageDescriptor | string => TYPE_LABELS[type] ?? type

interface FieldCopy {
  label: MessageDescriptor
  description?: MessageDescriptor
}

/** Looked up as `${type}.${key}` first, then by `key` alone, so shared keys carry one label. */
const FIELD_COPY: Record<string, FieldCopy> = {
  webhookUrl: { label: msg`Webhook URL` },
  url: { label: msg`URL` },
  bearerToken: { label: msg`Bearer token` },
  botToken: { label: msg`Bot token`, description: msg`The token @BotFather gave you.` },
  chatId: { label: msg`Chat ID`, description: msg`User, group or channel ID. Public channels can use @name.` },
  threadId: { label: msg`Topic ID`, description: msg`Posts into one topic of a forum group.` },
  silent: { label: msg`Send silently` },
  apiKey: { label: msg`API key` },
  channelId: { label: msg`Discord channel ID`, description: msg`Notifiarr posts here through its Discord bot.` },
  serverUrl: { label: msg`Server URL` },
  topic: { label: msg`Topic` },
  token: { label: msg`Access token` },
  priority: { label: msg`Priority` },
  appToken: { label: msg`Application token` },
  userKey: { label: msg`User key` },
  device: { label: msg`Device`, description: msg`Leave empty to send to every device.` },
  configKey: { label: msg`Config key`, description: msg`Uses a configuration saved on the Apprise server.` },
  urls: { label: msg`Notification URLs`, description: msg`Comma separated Apprise URLs, used when there is no config key.` },
  tag: { label: msg`Tag`, description: msg`Only notify services with this tag.` },
  channel: { label: msg`Channel`, description: msg`Overrides the default channel of the webhook.` },
  'Webhook.url': { label: msg`URL`, description: msg`Receives a JSON POST for each event.` },
  'SlackWebhook.webhookUrl': { label: msg`Webhook URL`, description: msg`An incoming webhook from Slack or Mattermost.` },
  'Ntfy.token': { label: msg`Access token`, description: msg`Only needed for protected topics.` },
  'Ntfy.priority': { label: msg`Priority`, description: msg`1 (lowest) to 5 (highest).` },
  'Gotify.appToken': { label: msg`Application token`, description: msg`Created under Apps in Gotify.` },
  'Gotify.priority': { label: msg`Priority`, description: msg`Higher numbers are more intrusive.` },
  'Pushover.appToken': { label: msg`Application token` },
  'Pushover.userKey': { label: msg`User key` },
  'Pushover.priority': { label: msg`Priority`, description: msg`-2 (lowest) to 2 (emergency).` },
}

/** Looked up by `${type}`, same approach as `TYPE_LABELS`, falling back to a generic placeholder. */
const NAME_PLACEHOLDERS: Partial<Record<NotificationType, MessageDescriptor>> = {
  Discord: msg`My Discord server`,
  Telegram: msg`My phone`,
  Ntfy: msg`Home server`,
  SlackWebhook: msg`Team channel`,
}
const GENERIC_NAME_PLACEHOLDER = msg`My connection`
const namePlaceholder = (type: NotificationType): MessageDescriptor => NAME_PLACEHOLDERS[type] ?? GENERIC_NAME_PLACEHOLDER

function useTypeOptions(providers: NotificationProviderDescriptor[] | undefined, current: NotificationType | undefined) {
  const renderLabel = useLabel()
  const { i18n } = useLingui()
  return useMemo(() => {
    const types = (providers ?? []).map((p) => p.type)
    if (current && !types.includes(current)) types.push(current)
    return types.map((value) => ({ value, label: renderLabel(typeLabel(value)) }))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [providers, current, renderLabel, i18n.locale])
}

const EMPTY_EVENTS: NotificationRequest['events'] = {
  chapterDownloaded: true,
  downloadFailed: true,
  newChapterAvailable: false,
  importCompleted: false,
  healthIssue: false,
  updateAvailable: false,
  seriesAdded: false,
  seriesRemoved: false,
  seriesArchived: false,
  requestSubmitted: false,
  requestResolved: false,
  manualMatchNeeded: false,
  seriesStatusChanged: false,
}

function toRequest(n: NotificationDto): NotificationRequest {
  return { name: n.name, type: n.type, enabled: n.enabled, config: { ...n.config }, events: n.events, tagIds: n.tagIds }
}

/** The stored code to a sentence. Anything the server adds later reads as a generic failure. */
function useDeliveryErrorText() {
  const { t } = useLingui()
  return (code: string | null) => {
    if (code?.startsWith('status:')) {
      const status = code.slice('status:'.length)
      return t`The service answered with HTTP ${status}`
    }
    if (code === 'timeout') return t`The service did not answer in time`
    if (code === 'network') return t`Could not reach the service`
    return t`The send failed`
  }
}

/**
 * What a connection last did: when it last got a message through, or that it couldn't. One that never sent
 * anything says nothing, since nothing is wrong with it.
 */
function useDeliveryStatus() {
  const { t } = useLingui()
  return (n: NotificationDto): RowStatus | null => {
    if (!n.enabled) return { tone: 'neutral', label: t`Off` }
    if (n.consecutiveFailures > 0) return { tone: 'danger', label: t`Couldn't send` }
    if (!n.lastSuccessAt) return null
    const day = formatRecentDate(n.lastSuccessAt)
    const time = formatTime(n.lastSuccessAt)
    const today = new Date(n.lastSuccessAt).toDateString() === new Date().toDateString()
    return { tone: 'ok', label: today ? t`Sent today, ${time}` : t`Sent ${day}` }
  }
}

/** For a failing connection the misses, the last error and when it last got through. */
function DeliveryDetail({ n }: { n: NotificationDto }) {
  const { t } = useLingui()
  const errorText = useDeliveryErrorText()
  const misses = n.consecutiveFailures
  if (!n.enabled || misses === 0) return null
  const lastSuccess = n.lastSuccessAt ? formatDateTime(n.lastSuccessAt) : null
  return (
    <span className="delivery-problem">
      {plural(misses, { one: '# miss in a row.', other: '# misses in a row.' })} {errorText(n.lastError)}.{' '}
      {lastSuccess ? t`Last delivered ${lastSuccess}.` : t`Never delivered.`}
    </span>
  )
}

function TagDot({ color }: { color: string }) {
  return <i className="tag-dot" style={{ '--bucket': `var(--mantine-color-${color}-6)` } as CSSProperties} />
}

function useTagOptions() {
  const { data: tags } = useTags()
  return useMemo(
    () => (tags ?? []).map((tag) => ({ value: String(tag.id), label: tag.label })),
    [tags],
  )
}

/** The scoped tags as chips for the connections table; "All series" is the unscoped default. */
function TagScope({ tagIds, tags }: { tagIds: number[]; tags: TagDto[] | undefined }) {
  if (tagIds.length === 0) {
    return (
      <Text size="sm" c="var(--ink-3)">
        <Trans>All series</Trans>
      </Text>
    )
  }
  const byId = new Map((tags ?? []).map((tag) => [tag.id, tag]))
  return (
    <TagChips>
      {tagIds.map((id) => {
        const tag = byId.get(id)
        if (!tag) return null
        return (
          <TagChip key={id} size="sm" dot={`var(--mantine-color-${tag.color}-6)`}>
            {tag.label}
          </TagChip>
        )
      })}
    </TagChips>
  )
}

const isBlank = (v: string | undefined) => !v || v.trim() === ''

function ConfigField({
  type,
  field,
  value,
  onChange,
}: {
  type: NotificationType
  field: NotificationFieldDescriptor
  value: string | undefined
  onChange: (value: string) => void
}) {
  const renderLabel = useLabel()
  const { t } = useLingui()
  const copy = FIELD_COPY[`${type}.${field.key}`] ?? FIELD_COPY[field.key]
  const label = copy ? renderLabel(copy.label) : field.key
  const description = copy?.description ? renderLabel(copy.description) : undefined
  const common = {
    label,
    description,
    required: field.required,
    placeholder: field.placeholder ?? undefined,
  }

  switch (field.kind) {
    case 'Secret':
      return <PasswordInput {...common} autoComplete="new-password" value={value ?? ''} onChange={(e) => onChange(e.currentTarget.value)} />
    case 'Number': {
      const { min, max } = field
      const rangeDescription =
        min != null && max != null
          ? t`${min} to ${max}`
          : min != null
            ? t`${min} or more`
            : max != null
              ? t`Up to ${max}`
              : undefined
      return (
        <NumberInput
          {...common}
          description={common.description ?? rangeDescription}
          min={min ?? undefined}
          max={max ?? undefined}
          allowDecimal={false}
          value={value ?? ''}
          onChange={(v) => onChange(v === '' ? '' : String(v))}
        />
      )
    }
    case 'Boolean':
      return (
        <Switch
          label={label}
          description={description}
          checked={value === 'true'}
          onChange={(e) => onChange(e.currentTarget.checked ? 'true' : 'false')}
        />
      )
    default:
      return <TextInput {...common} autoComplete="off" value={value ?? ''} onChange={(e) => onChange(e.currentTarget.value)} />
  }
}

function TypeIcon({ type }: { type: NotificationType }) {
  const { icon: Icon, color } = typeStyle(type)
  return (
    <span style={{ color, display: 'inline-flex' }}>
      <Icon size={16} />
    </span>
  )
}

/** Connection rows while the list loads: the row's name, badge and summary lines as bars. */
function ConnectionRowsSkeleton() {
  return (
    <div className="settings-rows delayed-fallback" aria-busy>
      {[0, 1].map((i) => (
        <div key={i} className="settings-row">
          <div className="settings-row-head">
            <div className="settings-row-text">
              <Skeleton h={16} w={180} maw="100%" radius="sm" />
              <Skeleton h={12} w={260} maw="100%" radius="sm" />
            </div>
          </div>
        </div>
      ))}
    </div>
  )
}

function TypeBadge({ type }: { type: NotificationType }) {
  const renderLabel = useLabel()
  return (
    <Badge size="sm" variant="light" color={typeStyle(type).color}>
      {renderLabel(typeLabel(type))}
    </Badge>
  )
}

/** The fields of one connection with Test and Save, in a window for a new one and under its row for the rest. */
function ConnectionEditor({
  id,
  start,
  onClose,
  onDelete,
  onDirty,
}: {
  /** Null for a connection that is not saved yet. */
  id: number | null
  /** As saved, or what a new one starts from. */
  start: NotificationRequest
  onClose: () => void
  onDelete?: () => void
  /** For a window that asks before it closes. Under a row the settings page asks. */
  onDirty?: (dirty: boolean) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { singleUser } = useAuth()
  const { data: providers } = useNotificationProviders()
  const { data: tags } = useTags()
  const tagOptions = useTagOptions()
  const create = useCreateNotification()
  const update = useUpdateNotification()
  const test = useTestNotification()
  const [form, setWhole] = useState(start)
  const typeOptions = useTypeOptions(providers, form.type)
  const descriptor = providers?.find((p) => p.type === form.type)
  const latest = useRef(form)
  latest.current = form

  const change = (next: NotificationRequest) => {
    setWhole(next)
    onDirty?.(JSON.stringify(next) !== JSON.stringify(start))
  }
  const setForm = (patch: Partial<NotificationRequest>) => change({ ...form, ...patch })
  const setConfig = (key: string, value: string) => {
    const config = { ...form.config }
    if (value === '') delete config[key]
    else config[key] = value
    setForm({ config })
  }
  const setEvent = (key: keyof NotificationRequest['events'], value: boolean) =>
    setForm({ events: { ...form.events, [key]: value } })
  useReportUnsaved(!onDirty && JSON.stringify(form) !== JSON.stringify(start))

  const save = () => {
    const onSuccess = () => {
      toast.show({ message: now`Saved`, color: 'var(--ok)' })
      // Typed on while it saved: that still waits for a Save of its own.
      if (id === null || latest.current === form) onClose()
    }
    const onError = (err: Error) => toast.show({ title: now`Save failed`, message: err.message, color: 'var(--danger)' })
    if (id === null) create.mutate(form, { onSuccess, onError })
    else update.mutate({ id, value: form }, { onSuccess, onError })
  }

  const runTest = () =>
    test.mutate({ value: form, id }, {
      onSuccess: (r) =>
        toast.show({
          message: r.success ? now`Test notification sent` : now`Test failed`,
          color: r.success ? 'var(--ok)' : 'var(--danger)',
        }),
      onError: (err: Error) => toast.show({ title: now`Test failed`, message: err.message, color: 'var(--danger)' }),
    })

  const missingRequired =
    isBlank(form.name) || (descriptor?.fields ?? []).some((f) => f.required && isBlank(form.config[f.key]))
  const buttons = (
    <>
      <Button variant="default" loading={test.isPending} disabled={missingRequired} onClick={runTest}>
        <Trans>Test</Trans>
      </Button>
      <Button variant="default" onClick={onClose}>
        <Trans>Cancel</Trans>
      </Button>
      <Button loading={create.isPending || update.isPending} disabled={missingRequired} onClick={save}>
        <Trans>Save</Trans>
      </Button>
    </>
  )

  return (
    <Stack>
      <TextInput
        label={t`Name`}
        placeholder={renderLabel(namePlaceholder(form.type))}
        required
        value={form.name}
        onChange={(e) => setForm({ name: e.currentTarget.value })}
      />
      <Select
        label={t`Type`}
        data={typeOptions}
        value={form.type}
        leftSection={<TypeIcon type={form.type} />}
        onChange={(v) => v && v !== form.type && setForm({ type: v as NotificationType, config: {} })}
        allowDeselect={false}
      />

      {descriptor?.fields.map((field) => (
        <ConfigField
          key={field.key}
          type={form.type}
          field={field}
          value={form.config[field.key]}
          onChange={(value) => setConfig(field.key, value)}
        />
      ))}

      <Switch
        label={t`Enabled`}
        checked={form.enabled}
        onChange={(e) => setForm({ enabled: e.currentTarget.checked })}
      />

      <MultiSelect
        label={t`Only for tagged series`}
        description={t`Leave empty to send for every series.`}
        data={tagOptions}
        value={form.tagIds.map(String)}
        onChange={(values) => setForm({ tagIds: values.map(Number) })}
        renderOption={({ option, checked }) => {
          const tag = (tags ?? []).find((tg) => String(tg.id) === option.value)
          return (
            <Group gap="xs" wrap="nowrap">
              {tag && <TagDot color={tag.color} />}
              <span>{option.label}</span>
              {checked && <Text size="xs" c="var(--ink-3)" ml="auto"><Trans>Selected</Trans></Text>}
            </Group>
          )
        }}
        clearable
        searchable
      />

      <Text size="sm" fw={600} mt="xs">
        <Trans>Events</Trans>
      </Text>
      <div className="service-events">
        {EVENT_GROUPS.filter((g) => !g.multiUserOnly || !singleUser).map((group) => (
          <Stack key={group.title.id} gap="xs">
            <Text size="xs" fw={600} c="var(--ink-3)">
              {renderLabel(group.title)}
            </Text>
            {group.fields.map((f) => (
              <Switch
                key={f.key}
                label={renderLabel(f.label)}
                description={f.description ? renderLabel(f.description) : undefined}
                checked={form.events[f.key]}
                onChange={(e) => setEvent(f.key, e.currentTarget.checked)}
              />
            ))}
          </Stack>
        ))}
      </div>

      {onDelete ? (
        <div className="settings-row-foot">
          <Button variant="subtle" color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={onDelete}>
            <Trans>Delete connection</Trans>
          </Button>
          <Group gap="xs">{buttons}</Group>
        </div>
      ) : (
        <ModalFooter>{buttons}</ModalFooter>
      )}
    </Stack>
  )
}

/** One saved connection, which opens in place. */
function ConnectionRow({ n, tags, onDelete }: { n: NotificationDto; tags: TagDto[] | undefined; onDelete: () => void }) {
  const deliveryStatus = useDeliveryStatus()
  const [open, setOpen] = useState(false)
  return (
    <SettingsRow
      icon={<TypeIcon type={n.type} />}
      title={n.name}
      chips={<TypeBadge type={n.type} />}
      status={deliveryStatus(n)}
      summary={
        <Group component="span" gap={6} wrap="wrap">
          <TagScope tagIds={n.tagIds} tags={tags} />
          <DeliveryDetail n={n} />
        </Group>
      }
      opened={open}
      onToggle={() => setOpen((value) => !value)}
      lazy
    >
      <ConnectionEditor id={n.id} start={toRequest(n)} onClose={() => setOpen(false)} onDelete={onDelete} />
    </SettingsRow>
  )
}

export function NotificationsSection() {
  const { t } = useLingui()
  const { data: providers } = useNotificationProviders()
  const connectionsQuery = useNotifications()
  const connections = connectionsQuery.data
  const phase = listState(connectionsQuery)
  const { data: tags } = useTags()
  const remove = useDeleteNotification()
  const [deleting, setDeleting] = useState<NotificationDto | null>(null)
  const [adding, setAdding] = useState<NotificationRequest | null>(null)
  const [typed, setTyped] = useState(false)

  const openNew = () => {
    if (!providers || providers.length === 0) return
    setTyped(false)
    setAdding({ name: '', type: providers[0].type, enabled: true, config: {}, events: { ...EMPTY_EVENTS }, tagIds: [] })
  }
  const deletingName = deleting?.name ?? ''

  return (
    <SettingsSection
      id="notifications"
      title={<Trans>Notification connections</Trans>}
      panelProps={{ p: 0 }}
      actions={
        <Button
          size="xs"
          variant="light"
          leftSection={<IconBellPlus size={16} />}
          onClick={openNew}
          disabled={!providers || providers.length === 0}
        >
          <Trans>Add notification</Trans>
        </Button>
      }
    >

      {phase === 'pending' ? (
        <ConnectionRowsSkeleton />
      ) : phase === 'offline' ? (
        <SettingsRowsBlock>
          <EmptyState compact title={t`Not available offline`} />
        </SettingsRowsBlock>
      ) : phase === 'error' ? (
        <SettingsRowsBlock>
          <ListError
            title={t`Couldn't load notification connections`}
            error={connectionsQuery.error}
            onRetry={connectionsQuery.refetch}
          />
        </SettingsRowsBlock>
      ) : connections && connections.length > 0 ? (
        <SettingsRows>
          {connections.map((n) => (
            <ConnectionRow key={n.id} n={n} tags={tags} onDelete={() => setDeleting(n)} />
          ))}
        </SettingsRows>
      ) : (
        <SettingsRowsBlock>
          <EmptyState
            compact
            mood="asleep"
            title={t`No connections yet`}
            description={t`Notifications stay in the bell until you add one.`}
          />
        </SettingsRowsBlock>
      )}

      <ConfirmDialog
        opened={deleting !== null}
        onClose={() => setDeleting(null)}
        title={<Trans>Delete {deletingName}?</Trans>}
        confirmLabel={<Trans>Delete connection</Trans>}
        loading={remove.isPending}
        onConfirm={() => {
          if (deleting) remove.mutate(deleting.id, { onSettled: () => setDeleting(null) })
        }}
      >
        <Trans>Nothing is sent to it any more. This can't be undone.</Trans>
      </ConfirmDialog>

      <Modal
        opened={adding !== null}
        onClose={() => setAdding(null)}
        dirty={adding !== null && typed}
        size={MODAL_SIZE.default}
        title={<ModalHeading title={t`Add notification`} />}
      >
        {adding && <ConnectionEditor id={null} start={adding} onClose={() => setAdding(null)} onDirty={setTyped} />}
      </Modal>
    </SettingsSection>
  )
}
