import { useMemo, useState, type ComponentType, type CSSProperties } from 'react'
import {
  ActionIcon,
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
  IconPencil,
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
import { formatDateTime } from '../format'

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
 * Where a connection stands, in the words every Settings connection uses: failing after any miss,
 * connected after a delivery, not tested until it has sent something, off when switched off.
 */
function useDeliveryStatus() {
  const { t } = useLingui()
  return (n: NotificationDto): RowStatus => {
    if (!n.enabled) return { tone: 'neutral', label: t`Off` }
    if (n.consecutiveFailures > 0) return { tone: 'danger', label: t`Failing` }
    if (!n.lastSuccessAt) return { tone: 'neutral', label: t`Not tested` }
    return { tone: 'ok', label: t`Connected` }
  }
}

/** When a connection last got through, and for a failing one the misses and the last error. */
function DeliveryDetail({ n }: { n: NotificationDto }) {
  const { t } = useLingui()
  const errorText = useDeliveryErrorText()
  if (!n.enabled) return null
  const misses = n.consecutiveFailures
  const lastSuccess = n.lastSuccessAt ? formatDateTime(n.lastSuccessAt) : null
  if (misses === 0) return lastSuccess ? <span className="delivery-detail">{t`Last delivered ${lastSuccess}.`}</span> : null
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
  const { icon: Icon, color } = typeStyle(type)
  return (
    <Badge size="sm" variant="light" color={color} leftSection={<Icon size={12} />}>
      {renderLabel(typeLabel(type))}
    </Badge>
  )
}

export function NotificationsSection() {
  const { t } = useLingui()
  const deliveryStatus = useDeliveryStatus()
  const renderLabel = useLabel()
  const { singleUser } = useAuth()
  const { data: providers } = useNotificationProviders()
  const connectionsQuery = useNotifications()
  const connections = connectionsQuery.data
  const phase = listState(connectionsQuery)
  const { data: tags } = useTags()
  const tagOptions = useTagOptions()
  const create = useCreateNotification()
  const update = useUpdateNotification()
  const remove = useDeleteNotification()
  const test = useTestNotification()
  const [deleting, setDeleting] = useState<NotificationDto | null>(null)

  const [editing, setEditing] = useState<{ id: number | null; form: NotificationRequest; start: NotificationRequest } | null>(null)
  const typeOptions = useTypeOptions(providers, editing?.form.type)
  const descriptor = providers?.find((p) => p.type === editing?.form.type)

  const openNew = () => {
    if (!providers || providers.length === 0) return
    const start: NotificationRequest = { name: '', type: providers[0].type, enabled: true, config: {}, events: { ...EMPTY_EVENTS }, tagIds: [] }
    setEditing({ id: null, form: start, start })
  }
  const openEdit = (n: NotificationDto) => {
    const start = toRequest(n)
    setEditing({ id: n.id, form: start, start })
  }
  const close = () => setEditing(null)

  const setForm = (patch: Partial<NotificationRequest>) =>
    setEditing((e) => (e ? { ...e, form: { ...e.form, ...patch } } : e))
  const setConfig = (key: string, value: string) =>
    setEditing((e) => {
      if (!e) return e
      const config = { ...e.form.config }
      if (value === '') delete config[key]
      else config[key] = value
      return { ...e, form: { ...e.form, config } }
    })
  const setEvent = (key: keyof NotificationRequest['events'], value: boolean) =>
    setEditing((e) => (e ? { ...e, form: { ...e.form, events: { ...e.form.events, [key]: value } } } : e))

  const save = () => {
    if (!editing) return
    const onSuccess = () => {
      toast.show({ message: now`Saved`, color: 'var(--ok)' })
      close()
    }
    const onError = (err: Error) => toast.show({ title: now`Save failed`, message: err.message, color: 'var(--danger)' })
    if (editing.id === null) create.mutate(editing.form, { onSuccess, onError })
    else update.mutate({ id: editing.id, value: editing.form }, { onSuccess, onError })
  }

  const runTest = () => {
    if (!editing) return
    test.mutate({ value: editing.form, id: editing.id }, {
      onSuccess: (r) =>
        toast.show({
          message: r.success ? now`Test notification sent` : now`Test failed`,
          color: r.success ? 'var(--ok)' : 'var(--danger)',
        }),
      onError: (err: Error) => toast.show({ title: now`Test failed`, message: err.message, color: 'var(--danger)' }),
    })
  }

  const deletingName = deleting?.name ?? ''
  const form = editing?.form
  const missingRequired =
    !form || isBlank(form.name) || (descriptor?.fields ?? []).some((f) => f.required && isBlank(form.config[f.key]))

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
          <Trans>Add connection</Trans>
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
            <SettingsRow
              key={n.id}
              title={n.name}
              chips={<TypeBadge type={n.type} />}
              status={deliveryStatus(n)}
              summary={
                <Group component="span" gap={6} wrap="wrap">
                  <TagScope tagIds={n.tagIds} tags={tags} />
                  <DeliveryDetail n={n} />
                </Group>
              }
              aside={
                <Group gap="xs" wrap="nowrap">
                  <ActionIcon variant="subtle" onClick={() => openEdit(n)} aria-label={t`Edit connection`}>
                    <IconPencil size={16} />
                  </ActionIcon>
                  <ActionIcon
                    variant="subtle"
                    color="var(--danger)"
                    onClick={() => setDeleting(n)}
                    aria-label={t`Delete connection`}
                  >
                    <IconTrash size={16} />
                  </ActionIcon>
                </Group>
              }
            />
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
        opened={editing !== null}
        onClose={close}
        dirty={editing !== null && JSON.stringify(editing.form) !== JSON.stringify(editing.start)}
        size={MODAL_SIZE.default}
        title={<ModalHeading title={editing?.id === null ? t`Add connection` : t`Edit connection`} />}
      >
        {form && (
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

            <ModalFooter>
              <Button variant="default" loading={test.isPending} disabled={missingRequired} onClick={runTest}>
                <Trans>Test</Trans>
              </Button>
              <Button variant="default" onClick={close}>
                <Trans>Cancel</Trans>
              </Button>
              <Button loading={create.isPending || update.isPending} disabled={missingRequired} onClick={save}>
                <Trans>Save</Trans>
              </Button>
            </ModalFooter>
          </Stack>
        )}
      </Modal>
    </SettingsSection>
  )
}
