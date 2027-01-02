import '../../../styles/quality-profile.css'
import { useId, useMemo, useState, type ReactNode } from 'react'
import { Button, Collapse, NumberInput, Switch, Text, TextInput, Textarea, UnstyledButton } from '@mantine/core'
import { plural, t as now } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  useCreateUpgradeProfile,
  useDeleteUpgradeProfile,
  useQualityFormats,
  useUpdateUpgradeProfile,
  useUpgradePreview,
  useUpgradeSettings,
  type FormatScoreDto,
  type QualityFormatDto,
  type QualityTierName,
  type UpgradeProfileDto,
  type UpgradeProfileInput,
} from '../../../api/upgrades'
import { formatNumber } from '../../../format'
import { IconChevronUp, IconCircleArrowUp, IconRuler, IconShield, IconTrash } from '../../../lib/icons'
import { usePhoneWidth } from '../../../lib/phoneWidth'
import { notifications } from '../../../lib/toast'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import { useUnsaved } from '../../ui/closeGuard'
import { DrillBack, DrillRow, useDrillPages } from '../../ui/DrillPanel'
import { DrillPanes } from '../../ui/DrillPanes'
import { Modal } from '../../ui/Modal'
import { ModalFooter, ModalHeading } from '../../ui/ModalShell'
import { MODAL_SIZE } from '../../ui/modalSizes'
import { StatusDot } from '../../ui/StatusDot'
import { SettingsGroupTitle } from '../SettingsGroupTitle'
import { SettingsHelp } from '../SettingsHelp'
import { SettingsNumberInput } from '../SettingsNumberInput'
import { ProfileEffect, ProfileEffectLine, type Effect } from './ProfileEffect'
import type { Ladder } from './ladder'
import { ProfileLadder } from './ProfileLadder'

/** Best first, as `UpgradeProfileDefaults.DefaultOrder` on the server has it. */
const KINDS: QualityTierName[] = ['volume', 'official', 'scanlator', 'aggregator', 'unknown']

const NEW_PROFILE: UpgradeProfileInput = {
  name: '',
  description: null,
  tiers: KINDS.map((tier) => ({ tier, allowed: true, grouped: false })),
  cutoff: 'aggregator',
  upgradesEnabled: false,
  minScoreDelta: 1,
  maxTierScoreDrop: 10,
  upgradeUntilScore: 0,
  formatScores: [],
  resolutionWeight: 10,
  compressionWeight: 10,
  pageTolerancePercent: 10,
  allowReplacingUnknown: true,
}

/** What Save sends, field by field, so nothing else of a stored profile goes along. */
function inputOf(p: UpgradeProfileInput): UpgradeProfileInput {
  return {
    name: p.name.trim(),
    description: p.description?.trim() || null,
    tiers: p.tiers,
    cutoff: p.cutoff,
    upgradesEnabled: p.upgradesEnabled,
    minScoreDelta: p.minScoreDelta,
    maxTierScoreDrop: p.maxTierScoreDrop,
    upgradeUntilScore: p.upgradeUntilScore,
    formatScores: p.formatScores,
    resolutionWeight: p.resolutionWeight,
    compressionWeight: p.compressionWeight,
    pageTolerancePercent: p.pageTolerancePercent,
    allowReplacingUnknown: p.allowReplacingUnknown,
  }
}

/** The order of the scores says nothing, and a score of 0 is none. */
const fingerprint = (p: UpgradeProfileInput) =>
  JSON.stringify({
    ...inputOf(p),
    tiers: p.tiers.map((row) => [row.tier, row.allowed, row.grouped]),
    formatScores: p.formatScores
      .filter((f) => f.score !== 0)
      .map((f) => [f.formatId, f.score])
      .sort((a, b) => a[0] - b[0]),
  })

const scoreOf = (scores: FormatScoreDto[], id: number) => scores.find((f) => f.formatId === id)?.score ?? 0

function withScore(scores: FormatScoreDto[], id: number, score: number): FormatScoreDto[] {
  if (score === 0) return scores.filter((f) => f.formatId !== id)
  return scores.some((f) => f.formatId === id)
    ? scores.map((f) => (f.formatId === id ? { ...f, score } : f))
    : [...scores, { formatId: id, score }]
}

type Page = 'main' | 'same' | 'points' | 'safety'
const PARENTS: Record<Page, Page> = { main: 'main', same: 'main', points: 'main', safety: 'main' }

export interface ProfileWindowProps {
  /** Null makes a new one. */
  profile: UpgradeProfileDto | null
  opened: boolean
  onClose: () => void
  onExited: () => void
}

/** A quality profile, with what it would do to the files there are beside it. */
export default function ProfileWindow({ profile, opened, onClose, onExited }: ProfileWindowProps) {
  const { t } = useLingui()
  const { data: settings } = useUpgradeSettings()
  const uses = profile?.seriesCount ?? 0
  const isDefault = profile !== null && settings?.defaultProfileId === profile.id
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      onExitTransitionEnd={onExited}
      size={MODAL_SIZE.xwide}
      phone="full"
      title={
        <ModalHeading
          title={profile ? t`Quality profile` : t`New quality profile`}
          description={
            uses > 0 ? (
              <Plural value={uses} one="# series uses it" other="# series use it" />
            ) : isDefault ? (
              <Trans>The default for series without one of their own</Trans>
            ) : undefined
          }
        />
      }
    >
      <ProfileForm profile={profile} isDefault={isDefault} onClose={onClose} />
    </Modal>
  )
}

function ProfileForm({
  profile,
  isDefault,
  onClose,
}: {
  profile: UpgradeProfileDto | null
  isDefault: boolean
  onClose: () => void
}) {
  const { t } = useLingui()
  const phone = usePhoneWidth()
  const pages = useDrillPages<Page>('main', PARENTS)
  const { data: formats } = useQualityFormats()
  const { data: settings } = useUpgradeSettings()
  const create = useCreateUpgradeProfile()
  const update = useUpdateUpgradeProfile()
  const [initial] = useState<UpgradeProfileInput>(() => inputOf(profile ?? NEW_PROFILE))
  const [draft, setDraft] = useState(initial)
  // Beside the draft, as the draft is what gets sent.
  const [beforeTie, setBeforeTie] = useState<Ladder['before']>()
  const set = (part: Partial<UpgradeProfileInput>) => setDraft((current) => ({ ...current, ...part }))
  const dirty = fingerprint(draft) !== fingerprint(initial)
  useUnsaved(dirty)

  const preview = useUpgradePreview(profile?.id ?? null, draft)
  const files = useMemo(() => preview.data && new Map(preview.data.tiers.map((row) => [row.tier, row.files])), [preview.data])
  const effect: Effect = {
    preview,
    upgradesEnabled: draft.upgradesEnabled,
    untilScore: draft.upgradeUntilScore,
    settings,
  }

  const saving = create.isPending || update.isPending
  const save = () => {
    const input = inputOf(draft)
    const done = (message: string) => {
      notifications.show({ message, color: 'var(--ok)' })
      onClose()
    }
    if (profile) update.mutate({ id: profile.id, ...input }, { onSuccess: () => done(now`Saved`) })
    else create.mutate(input, { onSuccess: () => done(now`Profile created`) })
  }

  const field = { draft, set }
  return (
    <>
      <div className="quality-profile">
        <div className="quality-profile-main">
          <DrillPanes page={pages.page} depth={pages.depth} bleed={6}>
            {pages.page === 'main' && (
              <div className="quality-profile-page">
                <div className="quality-profile-names">
                  <TextInput
                    label={t`Name`}
                    value={draft.name}
                    maxLength={60}
                    data-autofocus={profile ? undefined : true}
                    onChange={(e) => set({ name: e.currentTarget.value })}
                  />
                  <Textarea
                    label={t`Note`}
                    value={draft.description ?? ''}
                    maxLength={300}
                    autosize
                    minRows={1}
                    onChange={(e) => set({ description: e.currentTarget.value })}
                  />
                </div>
                <SwitchRow
                  label={t`Upgrade files`}
                  help={t`Off keeps the first copy.`}
                  checked={draft.upgradesEnabled}
                  onChange={(upgradesEnabled) => set({ upgradesEnabled })}
                />
                <ProfileLadder
                  ladder={{ ...draft, before: beforeTie }}
                  onChange={({ tiers, cutoff, before }) => {
                    set({ tiers, cutoff })
                    setBeforeTie(before)
                  }}
                  files={files}
                  stale={preview.stale}
                  untilScore={draft.upgradeUntilScore}
                  upgradesEnabled={draft.upgradesEnabled}
                  replacesUnknown={draft.allowReplacingUnknown}
                />
                <div className="quality-profile-rows">
                  <DrillRow
                    ref={pages.rowRef('same')}
                    icon={IconCircleArrowUp}
                    label={t`Within the same kind`}
                    value={<SameKindValue {...draft} />}
                    onClick={() => pages.open('same')}
                  />
                  <DrillRow
                    ref={pages.rowRef('points')}
                    icon={IconRuler}
                    label={t`What scores points`}
                    value={<PointsValue {...draft} />}
                    onClick={() => pages.open('points')}
                  />
                  <DrillRow
                    ref={pages.rowRef('safety')}
                    icon={IconShield}
                    label={t`Safety`}
                    value={<SafetyValue {...draft} />}
                    onClick={() => pages.open('safety')}
                  />
                </div>
                {profile && <DeleteProfile profile={profile} isDefault={isDefault} onDeleted={onClose} />}
              </div>
            )}
            {pages.page === 'same' && (
              <SubPage title={t`Within the same kind`} pages={pages}>
                <SameKindFields {...field} />
              </SubPage>
            )}
            {pages.page === 'points' && (
              <SubPage title={t`What scores points`} pages={pages}>
                <PointsFields {...field} formats={formats} />
              </SubPage>
            )}
            {pages.page === 'safety' && (
              <SubPage title={t`Safety`} pages={pages}>
                <SafetyFields {...field} />
              </SubPage>
            )}
          </DrillPanes>
        </div>
        {!phone && (
          <aside className="quality-profile-side" aria-label={t`With these choices`}>
            <ProfileEffect {...effect} />
          </aside>
        )}
      </div>
      <ModalFooter
        status={
          phone ? (
            <EffectBar {...effect} />
          ) : (
            dirty && (
              <StatusDot tone="warn">
                <Trans>Not saved</Trans>
              </StatusDot>
            )
          )
        }
      >
        <Button variant="default" onClick={onClose}>
          {dirty ? <Trans>Discard</Trans> : <Trans>Cancel</Trans>}
        </Button>
        <Button loading={saving} disabled={draft.name.trim().length === 0} onClick={save}>
          {profile ? <Trans>Save</Trans> : <Trans>Create</Trans>}
        </Button>
      </ModalFooter>
    </>
  )
}

/** On a phone there is no room beside the list: one line over Save, which opens the rest upwards. */
function EffectBar(effect: Effect) {
  const id = useId()
  const [open, setOpen] = useState(false)
  return (
    <div className="quality-effect-bar">
      <Collapse expanded={open} id={id}>
        <div className="quality-effect-sheet">
          <ProfileEffect {...effect} />
        </div>
      </Collapse>
      <UnstyledButton className="quality-effect-toggle" aria-expanded={open} aria-controls={id} onClick={() => setOpen(!open)}>
        <ProfileEffectLine {...effect} />
        <IconChevronUp size={16} aria-hidden />
      </UnstyledButton>
    </div>
  )
}

function SubPage({ title, pages, children }: { title: string; pages: ReturnType<typeof useDrillPages<Page>>; children: ReactNode }) {
  return (
    <>
      <DrillBack ref={pages.backRef} title={title} onBack={pages.back} />
      <div className="quality-profile-fields">{children}</div>
    </>
  )
}

function SwitchRow({
  label,
  help,
  checked,
  onChange,
}: {
  label: string
  help: string
  checked: boolean
  onChange: (checked: boolean) => void
}) {
  const id = useId()
  return (
    <div className="quality-switch">
      <label htmlFor={id} className="quality-switch-label">
        {label}
      </label>
      <span id={`${id}-help`} className="quality-switch-help">
        {help}
      </span>
      <Switch
        id={id}
        aria-describedby={`${id}-help`}
        checked={checked}
        onChange={(e) => onChange(e.currentTarget.checked)}
      />
    </div>
  )
}

interface FieldProps {
  draft: UpgradeProfileInput
  set: (part: Partial<UpgradeProfileInput>) => void
}

/** An equal score never replaces anything, so 0 works like 1. */
const gainOf = (minScoreDelta: number) => Math.max(1, minScoreDelta)

function SameKindValue({ minScoreDelta, upgradeUntilScore }: UpgradeProfileInput) {
  const gain = gainOf(minScoreDelta)
  const until = formatNumber(upgradeUntilScore)
  return upgradeUntilScore > 0 ? (
    <Plural
      value={gain}
      one={`When it scores # point better, up to a score of ${until}`}
      other={`When it scores # points better, up to a score of ${until}`}
    />
  ) : (
    <Plural value={gain} one="When it scores # point better" other="When it scores # points better" />
  )
}

function SameKindFields({ draft, set }: FieldProps) {
  const { t } = useLingui()
  return (
    <>
      <SettingsNumberInput
        label={t`Minimum score gain`}
        description={t`How many points better a copy of the same kind has to be.`}
        min={0}
        value={draft.minScoreDelta}
        onChange={(minScoreDelta) => set({ minScoreDelta })}
      />
      <SettingsNumberInput
        label={t`Upgrade until score`}
        description={t`A good enough file is still replaced until it scores this much. 0 stops at the line.`}
        min={0}
        value={draft.upgradeUntilScore}
        onChange={(upgradeUntilScore) => set({ upgradeUntilScore })}
      />
    </>
  )
}

function PointsValue({ resolutionWeight, compressionWeight, formatScores }: UpgradeProfileInput) {
  const { t } = useLingui()
  const scored = formatScores.filter((f) => f.score !== 0).length
  const parts = [
    resolutionWeight > 0 && t({ message: 'resolution', comment: 'Part of a list of what scores points: "Resolution, compression, 2 formats"' }),
    compressionWeight > 0 && t({ message: 'compression', comment: 'Part of a list of what scores points: "Resolution, compression, 2 formats"' }),
    scored > 0 && plural(scored, { one: '# format', other: '# formats' }),
  ].filter(Boolean)
  return parts.length > 0 ? <span className="quality-points">{parts.join(', ')}</span> : <Trans>Nothing</Trans>
}

function PointsFields({ draft, set, formats }: FieldProps & { formats: QualityFormatDto[] | undefined }) {
  const { t } = useLingui()
  return (
    <>
      <div>
        <SettingsGroupTitle mb={4}>
          <Trans>Measured quality</Trans>
        </SettingsGroupTitle>
        <SettingsHelp mb="xs">
          <Trans>Points for doubling each measurement. 0 turns it off.</Trans>
        </SettingsHelp>
        <div className="quality-profile-pair">
          <SettingsNumberInput
            label={t`Resolution weight`}
            min={0}
            max={50}
            value={draft.resolutionWeight}
            onChange={(resolutionWeight) => set({ resolutionWeight })}
          />
          <SettingsNumberInput
            label={t`Compression weight`}
            min={0}
            max={50}
            value={draft.compressionWeight}
            onChange={(compressionWeight) => set({ compressionWeight })}
          />
        </div>
      </div>
      <div>
        <SettingsGroupTitle mb={4}>
          <Trans>Format scores</Trans>
        </SettingsGroupTitle>
        {formats?.length === 0 ? (
          <Text size="sm" c="var(--ink-3)">
            <Trans>No quality formats yet.</Trans>
          </Text>
        ) : (
          <>
            <SettingsHelp mb="xs">
              <Trans>0 means the format isn't scored.</Trans>
            </SettingsHelp>
            <div className="quality-formats">
              {formats?.map(({ id, name }) => (
                <div key={id} className="quality-format">
                  <span>{name}</span>
                  <SettingsNumberInput
                    size="xs"
                    w={110}
                    aria-label={t`Score for ${name}`}
                    value={scoreOf(draft.formatScores, id)}
                    onChange={(score) => set({ formatScores: withScore(draft.formatScores, id, score) })}
                  />
                </div>
              ))}
            </div>
          </>
        )}
      </div>
    </>
  )
}

function SafetyValue({ pageTolerancePercent: percent, allowReplacingUnknown }: UpgradeProfileInput) {
  if (percent === 0) {
    return allowReplacingUnknown ? (
      <Trans>No fewer pages, unknown files replaced</Trans>
    ) : (
      <Trans>No fewer pages, unknown files kept</Trans>
    )
  }
  return allowReplacingUnknown ? (
    <Trans>Up to {percent}% fewer pages, unknown files replaced</Trans>
  ) : (
    <Trans>Up to {percent}% fewer pages, unknown files kept</Trans>
  )
}

function SafetyFields({ draft, set }: FieldProps) {
  const { t } = useLingui()
  return (
    <>
      <SettingsNumberInput
        label={t`Page tolerance %`}
        description={t`How much shorter than your file a copy may be.`}
        min={0}
        max={100}
        value={draft.pageTolerancePercent}
        onChange={(pageTolerancePercent) => set({ pageTolerancePercent })}
      />
      <NumberInput
        label={t`Maximum score loss for a higher kind`}
        description={t`Leave empty to let a higher kind always win.`}
        min={0}
        allowDecimal={false}
        allowNegative={false}
        value={draft.maxTierScoreDrop ?? ''}
        onChange={(value) => set({ maxTierScoreDrop: value === '' ? null : Number(value) || 0 })}
        classNames={{ wrapper: 'settings-number-field' }}
      />
      <SwitchRow
        label={t`Replace unknown files`}
        help={t`Files Maki can't tell the kind of.`}
        checked={draft.allowReplacingUnknown}
        onChange={(allowReplacingUnknown) => set({ allowReplacingUnknown })}
      />
    </>
  )
}

function DeleteProfile({
  profile: { id, name, seriesCount },
  isDefault,
  onDeleted,
}: {
  profile: UpgradeProfileDto
  isDefault: boolean
  onDeleted: () => void
}) {
  const { t } = useLingui()
  const remove = useDeleteUpgradeProfile()
  const [asking, setAsking] = useState(false)
  const blocker =
    seriesCount > 0 ? t`Unpin it from every series first` : isDefault ? t`Pick another default profile first` : null
  return (
    <div className="quality-delete">
      <Button
        size="xs"
        variant="subtle"
        color="var(--danger)"
        leftSection={<IconTrash size={16} />}
        disabled={blocker !== null}
        onClick={() => setAsking(true)}
      >
        <Trans>Delete profile</Trans>
      </Button>
      {blocker && (
        <Text size="xs" c="var(--ink-3)">
          {blocker}
        </Text>
      )}
      <ConfirmDialog
        opened={asking}
        onClose={() => setAsking(false)}
        title={<Trans>Delete {name}?</Trans>}
        confirmLabel={<Trans>Delete profile</Trans>}
        loading={remove.isPending}
        onConfirm={() =>
          remove.mutate(id, {
            onSuccess: () => {
              setAsking(false)
              notifications.show({ message: now`Deleted "${name}"`, color: 'var(--ok)' })
              onDeleted()
            },
          })
        }
      >
        <Trans>The profile is removed. This can't be undone.</Trans>
      </ConfirmDialog>
    </div>
  )
}
