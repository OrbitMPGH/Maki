import { lazy, useEffect, useRef, useState, type ReactNode } from 'react'
import { SettingsGroupTitle } from './SettingsGroupTitle'
import { ActionIcon, Button, Collapse, Group, MultiSelect, NumberInput, Select, Stack, Switch, TextInput } from '@mantine/core'
import { notifications } from '../../lib/toast'
import {
  IconArrowDown,
  IconFilter,
  IconPlus,
  IconTrash,
  IconTrophy,
} from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { EmptyState } from '../ui/EmptyState'
import { TagChip } from '../ui/TagChip'
import { SettingsRow, SettingsRows, SettingsRowsBlock, SettingsRowsState } from './SettingsRow'
import {
  FORMAT_CONDITION_TYPE_LABELS,
  FORMAT_CONDITION_TYPES,
  IMAGE_FORMATS,
  QUALITY_TIER_LABELS,
  SOURCE_KINDS,
  SOURCE_KIND_LABELS,
  useCreateQualityFormat,
  useDeleteQualityFormat,
  useQualityFormats,
  useUpdateQualityFormat,
  useUpgradeProfiles,
  useUpgradeSettings,
  type FormatConditionDto,
  type FormatConditionType,
  type QualityFormatDto,
  type QualityFormatInput,
  type UpgradeProfileDto,
} from '../../api/upgrades'
import { useSources } from '../../api/hooks'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { UnsavedSettingsContext, useReportUnsaved, useUnsavedInside } from './SaveButton'
import { SettingsSummary } from '../../pages/settings/SettingsGroup'
import { useLabel } from '../../i18n-context'
import { useKeptValue } from '../../lib/useKeptValue'
import { LazyOverlay } from '../LazyOverlay'
import { lastGoodEnough } from './qualityProfiles/ladder'

const loadWindow = () => lazy(() => import('./qualityProfiles/ProfileWindow'))

/**
 * The editor for a new item, which its button opens and closes. Once something is typed the button only
 * brings the reader back to it: Cancel is what throws it away.
 */
function useNewEditor() {
  const [open, setOpen] = useState(false)
  const [typed, relay] = useUnsavedInside()
  const box = useRef<HTMLDivElement>(null)
  const focusFirst = () => box.current?.querySelector<HTMLElement>('input')?.focus()
  useEffect(() => {
    if (!open) return
    const frame = requestAnimationFrame(focusFirst)
    return () => cancelAnimationFrame(frame)
  }, [open])
  return {
    open,
    close: () => setOpen(false),
    press: () => {
      if (open && typed) focusFirst()
      else setOpen(!open)
    },
    frame: (editor: ReactNode) => (
      <UnsavedSettingsContext value={relay}>
        <Collapse expanded={open} keepMounted={false}>
          <div ref={box}>
            <SettingsRowsBlock>{editor}</SettingsRowsBlock>
          </div>
        </Collapse>
      </UnsavedSettingsContext>
    ),
  }
}

/**
 * The quality profiles: which kinds of release a series prefers and when it stops looking for a better copy.
 * Each opens in its own window (qualityProfiles/ProfileWindow.tsx).
 */
export function UpgradeProfilesSection() {
  const { t } = useLingui()
  const profilesQuery = useUpgradeProfiles()
  const profiles = profilesQuery.data
  const { data: upgradeSettings, isError: noSettings } = useUpgradeSettings()
  const [editing, setEditing] = useState<UpgradeProfileDto | 'new' | null>(null)
  const shown = useKeptValue(editing)
  // One that failed to load is asked for again on the next press.
  const [{ Window }, setWindow] = useState(() => ({ Window: loadWindow() }))

  // Decided once, and one that comes into use is out of it for good, so no row leaves the list by itself.
  const [spare, setSpare] = useState<ReadonlySet<number> | null>(null)
  const [revealed, setRevealed] = useState(false)
  const list = useRef<HTMLDivElement>(null)
  const used = (p: UpgradeProfileDto) => p.seriesCount > 0 || upgradeSettings?.defaultProfileId === p.id
  if (!spare && profiles && (upgradeSettings || noSettings)) {
    setSpare(new Set(profiles.filter((p) => !used(p)).map((p) => p.id)))
  } else if (spare && profiles?.some((p) => spare.has(p.id) && used(p))) {
    setSpare(new Set(profiles.filter((p) => spare.has(p.id) && !used(p)).map((p) => p.id)))
  }
  const later = (profiles ?? []).filter((p) => spare?.has(p.id))
  const first = (profiles ?? []).filter((p) => !later.includes(p))
  const hidden = revealed ? 0 : later.length
  const rows = hidden > 0 ? first : [...first, ...later]
  const reveal = () => {
    setRevealed(true)
    requestAnimationFrame(() =>
      list.current?.querySelectorAll<HTMLElement>('.settings-row-head')[first.length]?.focus({ preventScroll: true }),
    )
  }

  return (
    <SettingsSection
      id="profiles"
      title={<Trans>Quality profiles</Trans>}
      description={
        <Trans>Pin one to a series from its Quality profile menu.</Trans>
      }
      actions={
        <Button size="xs" variant="light" leftSection={<IconPlus size={16} />} onClick={() => setEditing('new')}>
          <Trans>New profile</Trans>
        </Button>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRowsState query={profilesQuery} errorTitle={t`Couldn't load quality profiles`}>
        <div ref={list}>
          {rows.length > 0 && (
            <SettingsRows>
              {rows.map((profile) => (
                <ProfileRow key={profile.id} profile={profile} onOpen={() => setEditing(profile)} />
              ))}
            </SettingsRows>
          )}
        </div>
        {hidden > 0 && (
          <div className="service-more">
            <Button size="xs" variant="subtle" color="var(--neutral)" rightSection={<IconArrowDown size={16} />} onClick={reveal}>
              {first.length > 0 ? (
                <Plural value={hidden} one="# more profile no series uses" other="# more profiles no series uses" />
              ) : (
                <Plural value={hidden} one="# profile no series uses" other="# profiles no series uses" />
              )}
            </Button>
          </div>
        )}
        {profiles && profiles.length === 0 && (
          <SettingsRowsBlock>
            <EmptyState
              compact
              mood="asleep"
              title={t`No quality profiles yet`}
              description={t`Series without one use whatever the instance default is set to.`}
            />
          </SettingsRowsBlock>
        )}
      </SettingsRowsState>

      <LazyOverlay
        open={editing !== null}
        onFailed={() => {
          setWindow({ Window: loadWindow() })
          setEditing(null)
        }}
      >
        {(committed, onExited) =>
          shown && (
            <Window
              key={shown === 'new' ? 'new' : shown.id}
              profile={shown === 'new' ? null : shown}
              opened={committed && editing !== null}
              onClose={() => setEditing(null)}
              onExited={onExited}
            />
          )
        }
      </LazyOverlay>
    </SettingsSection>
  )
}

function ProfileRow({ profile, onOpen }: { profile: UpgradeProfileDto; onOpen: () => void }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { data: upgradeSettings } = useUpgradeSettings()
  const { name, seriesCount, upgradeUntilScore } = profile
  const isDefault = upgradeSettings?.defaultProfileId === profile.id
  const cutoff = renderLabel(QUALITY_TIER_LABELS[lastGoodEnough(profile)])
  const summary = !profile.upgradesEnabled
    ? t`Never upgrades`
    : upgradeUntilScore > 0
      ? t`Keeps taking better scoring copies until one scores ${upgradeUntilScore}`
      : t`Stops at ${cutoff}`

  return (
    <SettingsRow
      icon={<IconTrophy size={16} />}
      title={name}
      chips={
        isDefault && (
          <TagChip size="sm">
            <Trans>Default</Trans>
          </TagChip>
        )
      }
      note={<Plural value={seriesCount} one="# series" other="# series" />}
      status={
        !profile.upgradesEnabled
          ? { tone: 'neutral', label: t`Upgrades off` }
          : upgradeSettings?.enabled === false
            ? { tone: 'warn', label: t`Waits for the daily scan` }
            : { tone: 'ok', label: t`Upgrades on` }
      }
      summary={summary}
      onOpen={onOpen}
    />
  )
}

const DEFAULT_FORMAT: QualityFormatInput = {
  name: '',
  conditions: [{ type: 'minWidth', value: '', required: true, negate: false }],
}

/**
 * Named bundles of conditions a chapter file can match (a release group, a minimum resolution, an
 * image codec). Formats themselves carry no score; each profile decides what a match is worth,
 * which is why the scores are in the profile's window and this section only shapes what "matches" means.
 */
export function QualityFormatsSection() {
  const { t } = useLingui()
  const formatsQuery = useQualityFormats()
  const formats = formatsQuery.data
  const create = useCreateQualityFormat()
  const editor = useNewEditor()

  return (
    <SettingsSection
      id="formats"
      title={<Trans>Quality formats</Trans>}
      description={
        <Trans>Scores are set inside each profile.</Trans>
      }
      icon={IconFilter}
      summary={
        <SettingsSummary query={formatsQuery}>
          {() =>
            formatsQuery.data!.length === 0
              ? t`None`
              : plural(formatsQuery.data!.length, { one: '# format', other: '# formats' })
          }
        </SettingsSummary>
      }
      actions={
        <Button
          size="xs"
          variant="light"
          leftSection={<IconPlus size={16} />}
          onClick={editor.press}
        >
          <Trans>New format</Trans>
        </Button>
      }
      panelProps={{ p: 0 }}
    >

      {editor.frame(
        <FormatEditor
          key="new"
          initial={DEFAULT_FORMAT}
          submitLabel={t`Create`}
          busy={create.isPending}
          onCancel={editor.close}
          onSubmit={(input) =>
            create.mutate(input, {
              onSuccess: () => {
                editor.close()
                notifications.show({ message: now`Format created`, color: 'var(--ok)' })
              },
            })
          }
        />,
      )}

      <SettingsRowsState query={formatsQuery} errorTitle={t`Couldn't load quality formats`}>
        <SettingsRows>
          {(formats ?? []).map((format) => (
            <FormatRow key={format.id} format={format} />
          ))}
        </SettingsRows>
        {formats && formats.length === 0 && !editor.open && (
          <SettingsRowsBlock>
            <EmptyState compact mood="asleep" title={t`No quality formats yet.`} />
          </SettingsRowsBlock>
        )}
      </SettingsRowsState>
    </SettingsSection>
  )
}

function FormatRow({ format }: { format: QualityFormatDto }) {
  const { t } = useLingui()
  const [open, setOpen] = useState(false)
  const update = useUpdateQualityFormat()
  const remove = useDeleteQualityFormat()
  const [confirming, setConfirming] = useState(false)
  const { name, profileCount } = format
  const conditionCount = format.conditions.length

  return (
    <SettingsRow
      title={name}
      chips={
        <TagChip size="sm">
          <Plural value={conditionCount} one="# condition" other="# conditions" />
        </TagChip>
      }
      summary={<Plural value={profileCount} one="Scored in # profile" other="Scored in # profiles" />}
      opened={open}
      onToggle={() => setOpen((value) => !value)}
      lazy
    >
      <FormatEditor
        initial={format}
        submitLabel={t`Save`}
        busy={update.isPending}
        onCancel={() => setOpen(false)}
        onDelete={() => setConfirming(true)}
        deleting={remove.isPending}
        onSubmit={(input) =>
          update.mutate(
            { id: format.id, ...input },
            { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
          )
        }
      />

      <ConfirmDialog
        opened={confirming}
        onClose={() => setConfirming(false)}
        title={<Trans>Delete {name}?</Trans>}
        confirmLabel={<Trans>Delete format</Trans>}
        loading={remove.isPending}
        onConfirm={() =>
          remove.mutate(format.id, {
            onSuccess: () => {
              setConfirming(false)
              notifications.show({ message: now`Deleted "${name}"`, color: 'var(--ok)' })
            },
          })
        }
      >
        <Trans>Removed from every profile that scores it. This can't be undone.</Trans>
      </ConfirmDialog>
    </SettingsRow>
  )
}

function isNumericType(type: FormatConditionType): boolean {
  return type === 'minWidth' || type === 'minBytesPerPage' || type === 'minPages'
}

function splitValue(value: string): string[] {
  return value
    .split(',')
    .map((v) => v.trim())
    .filter(Boolean)
}

function formatFingerprint(format: QualityFormatInput): string {
  const conditions = format.conditions.map((c) => ({ type: c.type, value: c.value, required: c.required, negate: c.negate }))
  return JSON.stringify({ name: format.name.trim(), conditions })
}

function FormatEditor({
  initial,
  submitLabel,
  busy,
  onSubmit,
  onCancel,
  onDelete,
  deleting,
}: {
  initial: QualityFormatInput
  submitLabel: string
  busy: boolean
  onSubmit: (input: QualityFormatInput) => void
  onCancel: () => void
  onDelete?: () => void
  deleting?: boolean
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { data: sources } = useSources()
  const [name, setName] = useState(initial.name)
  const [conditions, setConditions] = useState<FormatConditionDto[]>(initial.conditions)
  useReportUnsaved(formatFingerprint({ name, conditions }) !== formatFingerprint(initial))

  const sourceOptions = (sources ?? []).map((s) => ({ value: s.name, label: s.displayName }))
  const sourceKindOptions = SOURCE_KINDS.map((kind) => ({ value: kind, label: renderLabel(SOURCE_KIND_LABELS[kind]) }))
  const imageFormatOptions = IMAGE_FORMATS.map((format) => ({ value: format, label: format.toUpperCase() }))

  const updateCondition = (index: number, patch: Partial<FormatConditionDto>) =>
    setConditions((current) => current.map((c, i) => (i === index ? { ...c, ...patch } : c)))

  const removeCondition = (index: number) =>
    setConditions((current) => current.filter((_, i) => i !== index))

  const addCondition = () =>
    setConditions((current) => [...current, { type: 'minWidth', value: '', required: true, negate: false }])

  return (
    <Stack gap="md">
      <TextInput
        label={t`Name`}
        value={name}
        maxLength={60}
        onChange={(e) => setName(e.currentTarget.value)}
      />

      <div>
        <SettingsGroupTitle mb={4}>
          <Trans>Conditions</Trans>
        </SettingsGroupTitle>
        <Stack gap="xs">
          {conditions.map((condition, index) => (
            <div key={index} className="condition-row">
              <Group align="flex-end" gap="xs" wrap="wrap">
                <Select
                  label={t`Type`}
                  value={condition.type}
                  onChange={(value) =>
                    value && updateCondition(index, { type: value as FormatConditionType, value: '' })
                  }
                  data={FORMAT_CONDITION_TYPES.map((type) => ({
                    value: type,
                    label: renderLabel(FORMAT_CONDITION_TYPE_LABELS[type]),
                  }))}
                  w={220}
                />

                {condition.type === 'sourceIs' && (
                  <MultiSelect
                    label={t`Sources`}
                    value={splitValue(condition.value)}
                    onChange={(values) => updateCondition(index, { value: values.join(',') })}
                    data={sourceOptions}
                    searchable
                    w={260}
                  />
                )}
                {condition.type === 'sourceKindIs' && (
                  <MultiSelect
                    label={t`Kinds`}
                    value={splitValue(condition.value)}
                    onChange={(values) => updateCondition(index, { value: values.join(',') })}
                    data={sourceKindOptions}
                    w={260}
                  />
                )}
                {condition.type === 'imageFormatIs' && (
                  <MultiSelect
                    label={t`Image formats`}
                    value={splitValue(condition.value)}
                    onChange={(values) => updateCondition(index, { value: values.join(',') })}
                    data={imageFormatOptions}
                    w={260}
                  />
                )}
                {(condition.type === 'groupMatches' || condition.type === 'releaseNameMatches') && (
                  <TextInput
                    label={t`Regex`}
                    value={condition.value}
                    onChange={(e) => updateCondition(index, { value: e.currentTarget.value })}
                    w={260}
                  />
                )}
                {condition.type === 'languageIs' && (
                  <TextInput
                    label={t`Language codes`}
                    placeholder="en, ja"
                    value={condition.value}
                    onChange={(e) => updateCondition(index, { value: e.currentTarget.value })}
                    w={260}
                  />
                )}
                {isNumericType(condition.type) && (
                  <NumberInput
                    label={t`Value`}
                    min={0}
                    allowDecimal={false}
                    allowNegative={false}
                    value={condition.value === '' ? '' : Number(condition.value)}
                    onChange={(value) => updateCondition(index, { value: value === '' ? '' : String(value) })}
                    w={140}
                  />
                )}

                <Switch
                  label={t`Required`}
                  checked={condition.required}
                  onChange={(e) => updateCondition(index, { required: e.currentTarget.checked })}
                />
                <Switch
                  label={t`Negate`}
                  checked={condition.negate}
                  onChange={(e) => updateCondition(index, { negate: e.currentTarget.checked })}
                />

                <ActionIcon
                  variant="subtle"
                  color="var(--danger)"
                  onClick={() => removeCondition(index)}
                  disabled={conditions.length <= 1}
                  aria-label={t`Remove condition`}
                >
                  <IconTrash size={16} />
                </ActionIcon>
              </Group>
            </div>
          ))}
        </Stack>
        <Button
          size="xs"
          variant="subtle"
          mt="xs"
          leftSection={<IconPlus size={16} />}
          onClick={addCondition}
        >
          <Trans>Add condition</Trans>
        </Button>
      </div>

      <div className="settings-row-foot">
        {onDelete ? (
          <Button
            size="xs"
            variant="subtle"
            color="var(--danger)"
            leftSection={<IconTrash size={16} />}
            loading={deleting}
            onClick={onDelete}
          >
            <Trans>Delete format</Trans>
          </Button>
        ) : (
          <span />
        )}
        <Group gap="xs">
          <Button size="xs" variant="subtle" color="var(--neutral)" onClick={onCancel}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            size="xs"
            loading={busy}
            disabled={name.trim().length === 0 || conditions.length === 0}
            onClick={() => onSubmit({ name: name.trim(), conditions })}
          >
            {submitLabel}
          </Button>
        </Group>
      </div>
    </Stack>
  )
}
