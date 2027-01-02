import { useRef, useState, type ReactNode } from 'react'
import { Button, Collapse, Group, Input, MultiSelect, SegmentedControl, Select, Stack, Switch, TextInput, VisuallyHidden } from '@mantine/core'
import { notifications } from '../../lib/toast'
import { IconPlus, IconTrash } from '../../lib/icons'
import {
  SERIES_TYPES,
  SERIES_TYPE_LABELS,
  useCreateReadingProfile,
  useDeleteReadingProfile,
  useReadingProfiles,
  useUpdateReadingProfile,
  type ReadingProfile,
  type ReadingProfileInput,
} from '../../api/readingProfiles'
import {
  BACKGROUNDS,
  DEFAULT_PREFS,
  MAX_WIDTH_MAX,
  MAX_WIDTH_MIN,
  backgroundChoice,
  type BackgroundChoice,
  type ReaderPrefs,
} from '../../pages/reader/prefs'
import TapZoneSettings from '../../pages/reader/TapZoneSettings'
import { useReaderSettings, useSaveReaderSettings } from '../../api/reader'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { TagChip } from '../ui/TagChip'
import { useShownInline } from '../../lib/inlineErrors'
import { SettingsRow, SettingsRows, SettingsRowsBlock, SettingsRowsState } from './SettingsRow'
import type { ListQuery } from '../ui/ListState'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { useNewControlMark } from '../../pages/settings/newSettings'
import { NewSettingPill } from './NewSettingPill'
import { useLabel } from '../../i18n-context'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { SettingsNumberInput } from './SettingsNumberInput'
import { ProfilePage } from './ProfilePage'
import { UnsavedSettingsContext, useReportUnsaved, useUnsavedInside } from './SaveButton'
import {
  ENHANCE_FALLBACKS,
  ENHANCE_PROGRESS_STYLES,
  ENHANCE_LEVELS,
  BROWSER_ENHANCE_METHODS,
  SERVER_ENHANCE_METHODS,
  ENHANCE_SKIP_TIERS,
  effectiveEnhanceMethod,
  enhanceMethodInfo,
  isServerMethod,
} from '../../pages/reader/enhanceMethods'

const MODE_LABELS: Record<ReaderPrefs['mode'], MessageDescriptor> = {
  paged: msg`Single page`,
  double: msg`Two pages`,
  vertical: msg`Continuous`,
}

const DIRECTION_LABELS: Record<ReaderPrefs['direction'], MessageDescriptor> = {
  ltr: msg`left to right`,
  rtl: msg`right to left`,
}

const FIT_LABELS: Record<ReaderPrefs['fit'], MessageDescriptor> = {
  width: msg`fit width`,
  height: msg`fit height`,
  screen: msg`fit screen`,
  original: msg`1:1`,
}

/** `renderLabel` comes from the caller's own `useLabel()` so this stays a plain function, not a hook. */
function summarize(
  prefs: ReaderPrefs,
  renderLabel: (label: MessageDescriptor) => string,
  enhanceDefault: string | null | undefined,
): string {
  const parts = [
    renderLabel(MODE_LABELS[prefs.mode]),
    renderLabel(DIRECTION_LABELS[prefs.direction]),
    renderLabel(FIT_LABELS[prefs.fit]),
  ]
  if (prefs.enhance !== 'off') {
    const effective = effectiveEnhanceMethod(prefs, enhanceDefault)
    const method = enhanceMethodInfo(effective)
    const levelInfo = ENHANCE_LEVELS.find((l) => l.value === prefs.enhance)
    const level = levelInfo ? renderLabel(levelInfo.label) : prefs.enhance
    const methodLabel = method ? renderLabel(method.label) : effective
    parts.push(now`enhance ${level}, ${methodLabel}`)
  }
  return parts.join(', ')
}

/**
 * The built-in reader's settings: the Default every series falls back to, then the user's named
 * presets and which series types each one is picked for automatically. Default is edited with the
 * same form as a profile, so the two can't drift apart in which options they offer.
 * <p>
 * The type claim is the whole point: a manhwa opens as a continuous left-to-right strip and a manga
 * stays single-page right-to-left with nothing configured per series. A type belongs to at most one
 * profile, so the server refuses a second claimant rather than silently picking one.
 */
export function ReadingProfilesSection() {
  const { t } = useLingui()
  const profilesQuery = useReadingProfiles()
  const settingsQuery = useReaderSettings()
  const profiles = profilesQuery.data
  // The rows need both: the profiles, and the reader settings that hold Default.
  const rowsQuery: ListQuery = {
    data: settingsQuery.data !== undefined ? profiles : undefined,
    isError: profilesQuery.isError || settingsQuery.isError,
    error: profilesQuery.error ?? settingsQuery.error,
    isFetching: profilesQuery.isFetching || settingsQuery.isFetching,
    refetch: () =>
      Promise.all([
        profilesQuery.isError && profilesQuery.refetch(),
        settingsQuery.isError && settingsQuery.refetch(),
      ]),
  }
  // The rows show one error; when both requests fail, the second one is on screen too, so it must not toast.
  useShownInline(settingsQuery.error, profilesQuery.isError && settingsQuery.isError && rowsQuery.data === undefined)
  const create = useCreateReadingProfile()
  const [creating, setCreating] = useState(false)
  const [newUnsaved, relay] = useUnsavedInside()
  const newEditor = useRef<HTMLDivElement>(null)
  const mark = useNewControlMark(
    'skip-recap',
    'hide-credit-pages',
    'progress-rail',
    'adaptive-scrolling',
    'page-backgrounds',
    'tap-zone-layouts',
    'max-page-width',
  )

  return (
    <SettingsSection
      id="reader"
      title={<Trans>Reader profiles</Trans>}
      description={
        <Trans>Series types no profile covers use Default.</Trans>
      }
      actions={
        <Button
          size="xs"
          variant="light"
          leftSection={<IconPlus size={16} />}
          onClick={() => {
            // A second press closes an empty editor. One with something in it stays, and only Cancel drops that.
            if (creating && newUnsaved) newEditor.current?.querySelector('input')?.focus()
            else setCreating(!creating)
          }}
        >
          <Trans>New profile</Trans>
        </Button>
      }
      panelProps={{ p: 0 }}
    >
      <Collapse expanded={creating} keepMounted={false}>
        <SettingsRowsBlock>
          <UnsavedSettingsContext value={relay}>
            <div ref={newEditor}>
              <ProfileEditor
                key="new"
                // A profile's layout is a deliberate choice, so detection stays off until asked for.
                initial={{ name: '', prefs: { ...DEFAULT_PREFS, autoWebtoon: false }, seriesTypes: [] }}
                taken={(profiles ?? []).flatMap((p) => p.seriesTypes)}
                submitLabel={t`Create`}
                busy={create.isPending}
                onCancel={() => setCreating(false)}
                onSubmit={(input) =>
                  create.mutate(input, {
                    onSuccess: () => {
                      setCreating(false)
                      notifications.show({ message: now`Profile created`, color: 'var(--ok)' })
                    },
                  })
                }
              />
            </div>
          </UnsavedSettingsContext>
        </SettingsRowsBlock>
      </Collapse>

      <div id="setting-adaptive-scrolling" {...mark}>
        {/* Default and the three profiles a new install starts with. */}
        <SettingsRowsState query={rowsQuery} errorTitle={t`Couldn't load your reader profiles`} rows={4}>
          <SettingsRows>
            <DefaultRow />
            {(profiles ?? []).map((profile) => (
              <ProfileRow key={profile.id} profile={profile} all={profiles ?? []} />
            ))}
          </SettingsRows>
        </SettingsRowsState>
      </div>
    </SettingsSection>
  )
}

/** The fallback under every profile. Stored with the reader settings, not as a profile row. */
function DefaultRow() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [open, setOpen] = useState(false)
  const { data: settings } = useReaderSettings()
  const save = useSaveReaderSettings()
  const prefs = settings?.defaults ?? DEFAULT_PREFS
  const name = t`Default`

  return (
    <SettingsRow
      lead={<ProfilePage prefs={prefs} />}
      title={name}
      chips={
        <TagChip size="sm">
          <Trans>Everything else</Trans>
        </TagChip>
      }
      summary={summarize(prefs, renderLabel, settings?.enhanceDefault)}
      opened={open}
      onToggle={settings ? () => setOpen((value) => !value) : undefined}
      lazy
    >
      {settings && (
        <ProfileEditor
          fixed
          initial={{ name, prefs, seriesTypes: [] }}
          taken={[]}
          submitLabel={t`Save`}
          busy={save.isPending}
          onCancel={() => setOpen(false)}
          onSubmit={(input) =>
            save.mutate(
              { defaults: input.prefs },
              { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
            )
          }
        />
      )}
    </SettingsRow>
  )
}

function ProfileRow({ profile, all }: { profile: ReadingProfile; all: ReadingProfile[] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [open, setOpen] = useState(false)
  const update = useUpdateReadingProfile()
  const remove = useDeleteReadingProfile()
  const [confirming, setConfirming] = useState(false)
  const { name } = profile
  const { data: readerSettings } = useReaderSettings()

  return (
    <SettingsRow
      lead={<ProfilePage prefs={profile.prefs} />}
      title={profile.name}
      chips={profile.seriesTypes.map((type) => (
        <TagChip key={type} size="sm">
          {renderLabel(SERIES_TYPE_LABELS[type] ?? type)}
        </TagChip>
      ))}
      summary={summarize(profile.prefs, renderLabel, readerSettings?.enhanceDefault)}
      opened={open}
      onToggle={() => setOpen((value) => !value)}
      // Mounted only while open, so reopening after a cancel starts from the saved profile instead
      // of the abandoned edit.
      lazy
    >
      <ProfileEditor
        initial={profile}
        // Types claimed elsewhere are removed from the picker so a save can't fail on a clash
        // the user had no way to see.
        taken={all.filter((p) => p.id !== profile.id).flatMap((p) => p.seriesTypes)}
        submitLabel={t`Save`}
        busy={update.isPending}
        onCancel={() => setOpen(false)}
        onDelete={() => setConfirming(true)}
        deleting={remove.isPending}
        onSubmit={(input) =>
          update.mutate(
            { id: profile.id, ...input },
            { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
          )
        }
      />

      <ConfirmDialog
        opened={confirming}
        onClose={() => setConfirming(false)}
        title={<Trans>Delete {name}?</Trans>}
        confirmLabel={<Trans>Delete profile</Trans>}
        loading={remove.isPending}
        onConfirm={() =>
          remove.mutate(profile.id, {
            onSuccess: () => {
              setConfirming(false)
              notifications.show({ message: now`Deleted "${name}"`, color: 'var(--ok)' })
            },
          })
        }
      >
        <Trans>The profile and its reader settings are removed. This can't be undone.</Trans>
      </ConfirmDialog>
    </SettingsRow>
  )
}

function Choice({
  label,
  description,
  value,
  onChange,
  data,
}: {
  label: string
  description?: string
  value: string
  onChange: (value: string) => void
  data: { value: string; label: ReactNode }[]
}) {
  return (
    <Input.Wrapper label={label} description={description}>
      <SegmentedControl aria-label={label} fullWidth mt={4} value={value} onChange={onChange} data={data} />
    </Input.Wrapper>
  )
}

function ProfileEditor({
  fixed = false,
  initial,
  taken,
  submitLabel,
  busy,
  onSubmit,
  onCancel,
  onDelete,
  deleting,
}: {
  /** The Default row: no name to edit and no series types to claim. */
  fixed?: boolean
  initial: ReadingProfileInput
  /** Series types another profile already covers; offered but disabled. */
  taken: string[]
  submitLabel: string
  busy: boolean
  onSubmit: (input: ReadingProfileInput) => void
  onCancel: () => void
  /** Saved profiles only: puts Delete at the start of the editor's footer. */
  onDelete?: () => void
  deleting?: boolean
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [name, setName] = useState(initial.name)
  const [types, setTypes] = useState<string[]>(initial.seriesTypes)
  const [prefs, setPrefs] = useState<ReaderPrefs>(initial.prefs)
  const set = (patch: Partial<ReaderPrefs>) => setPrefs((current) => ({ ...current, ...patch }))
  // A reader who never picked a method gets the server's default, so the editor shows that one.
  const { data: readerSettings } = useReaderSettings()
  const method = effectiveEnhanceMethod(prefs, readerSettings?.enhanceDefault)
  const methodInfo = enhanceMethodInfo(method)
  useReportUnsaved(
    JSON.stringify({ name, types, prefs }) !==
      JSON.stringify({ name: initial.name, types: initial.seriesTypes, prefs: initial.prefs }),
  )

  return (
    <Stack gap="sm">
      {!fixed && (
        <>
          <TextInput
            label={t`Name`}
            value={name}
            maxLength={60}
            onChange={(e) => setName(e.currentTarget.value)}
          />

          <MultiSelect
            label={t`Applies automatically to`}
            description={t`Leave empty to use this profile only on series you pin it to.`}
            value={types}
            onChange={setTypes}
            data={SERIES_TYPES.map((type) => {
              const typeLabel = renderLabel(SERIES_TYPE_LABELS[type])
              return {
                value: type,
                label: taken.includes(type) ? t`${typeLabel} (another profile)` : typeLabel,
                disabled: taken.includes(type),
              }
            })}
          />
        </>
      )}

      <Group grow align="flex-start">
        <Choice
          label={t`Layout`}
          value={prefs.mode}
          onChange={(value) => set({ mode: value as ReaderPrefs['mode'] })}
          data={[
            { value: 'paged', label: t`Single` },
            { value: 'double', label: t`Double` },
            { value: 'vertical', label: t`Continuous` },
          ]}
        />
        <Choice
          label={t`Direction`}
          value={prefs.direction}
          onChange={(value) => set({ direction: value as ReaderPrefs['direction'] })}
          data={[
            {
              value: 'rtl',
              label: (
                <>
                  <VisuallyHidden>{t`Right to left`}</VisuallyHidden>
                  <span aria-hidden>
                    {'← '}
                    {t({ message: 'RTL', comment: 'Short for "right to left", the reading direction' })}
                  </span>
                </>
              ),
            },
            {
              value: 'ltr',
              label: (
                <>
                  <VisuallyHidden>{t`Left to right`}</VisuallyHidden>
                  <span aria-hidden>
                    {t({ message: 'LTR', comment: 'Short for "left to right", the reading direction' })}
                    {' →'}
                  </span>
                </>
              ),
            },
          ]}
        />
      </Group>
      <Choice
        label={t`Page fit`}
        value={prefs.fit}
        onChange={(value) => set({ fit: value as ReaderPrefs['fit'] })}
        data={[
          { value: 'height', label: t`Fit height` },
          { value: 'width', label: t`Fit width` },
          { value: 'screen', label: t`Fit screen` },
          { value: 'original', label: t`Original size (1:1)` },
        ]}
      />
      {prefs.fit === 'original' && (
          <SettingsNumberInput
            label={t`Scale`}
            suffix="%"
            min={25}
            max={400}
            step={5}
            value={prefs.scale}
            onChange={(value) => set({ scale: value })}
          />
        )}
      {(prefs.fit === 'width' || prefs.fit === 'screen') && (
        <SettingsNumberInput
          label={
            <>
              {t`Max page width`}
              <NewSettingPill id="max-page-width" />
            </>
          }
          description={t`Continuous layout only. 0 is no limit.`}
          suffix=" px"
          min={0}
          max={MAX_WIDTH_MAX}
          step={50}
          value={prefs.maxWidth}
          settle={(value) => (value <= 0 || value >= MAX_WIDTH_MAX ? 0 : Math.max(value, MAX_WIDTH_MIN))}
          onChange={(value) => set({ maxWidth: value })}
        />
      )}

      <Group grow align="flex-start">
        <Select
          label={
            <>
              {t`Background`}
              <NewSettingPill id="page-backgrounds" />
            </>
          }
          allowDeselect={false}
          value={backgroundChoice(prefs.background)}
          onChange={(value) => set({ background: BACKGROUNDS[(value as BackgroundChoice | null) ?? 'dark'] })}
          data={[
            { value: 'dark', label: t`Dark` },
            { value: 'oled', label: t`OLED black` },
            { value: 'white', label: t`White` },
            { value: 'grey', label: t`Grey` },
            { value: 'auto', label: t`Auto` },
          ]}
        />
        <SettingsNumberInput
          label={t`Dim`}
          suffix="%"
          min={0}
          max={80}
          step={5}
          value={prefs.dim}
          onChange={(value) => set({ dim: value })}
        />
      </Group>

      <Choice
        label={t`Colour filter`}
        value={prefs.filter}
        onChange={(value) => set({ filter: value as ReaderPrefs['filter'] })}
        data={[
          { value: 'none', label: t`None` },
          { value: 'grayscale', label: t`Gray` },
          { value: 'sepia', label: t`Sepia` },
          { value: 'invert', label: t`Invert` },
        ]}
      />

      <Group grow align="flex-start">
        <SettingsNumberInput
          label={t`Page gap`}
          description={t`Continuous layout only.`}
          min={0}
          max={64}
          value={prefs.pageGap}
          onChange={(value) => set({ pageGap: value })}
        />
        <SettingsNumberInput
          label={t`Preload`}
          description={t`Paged layouts only. Pages fetched ahead.`}
          min={0}
          max={10}
          value={prefs.preload}
          onChange={(value) => set({ preload: value })}
        />
      </Group>

      <Group grow align="flex-start">
        <Choice
          label={t`Wide pages`}
          description={t`Single page layout only.`}
          value={prefs.splitWide}
          onChange={(value) => set({ splitWide: value as ReaderPrefs['splitWide'] })}
          data={[
            { value: 'off', label: t`Whole` },
            { value: 'split', label: t`Split` },
            { value: 'rotate', label: t`Rotate` },
          ]}
        />
      </Group>

      <Group grow align="flex-start">
        <Choice
          label={t`Enhance`}
          description={t`Sharpen soft pages. Auto does it only when a page is shown larger than its source or looks blurry.`}
          value={prefs.enhance}
          onChange={(value) => set({ enhance: value as ReaderPrefs['enhance'] })}
          data={ENHANCE_LEVELS.map((level) => ({ value: level.value, label: renderLabel(level.label) }))}
        />
        {prefs.enhance !== 'off' && (
          <Select
            label={t`Method`}
            description={
              isServerMethod(method)
                ? t`Server methods apply only when the admin has enabled them; otherwise the fallback is used.`
                : methodInfo && renderLabel(methodInfo.hint)
            }
            allowDeselect={false}
            value={method}
            onChange={(value) => value && set({ enhanceMethod: value as ReaderPrefs['enhanceMethod'], enhanceMethodPicked: true })}
            data={[
              { group: t`On this device`, items: BROWSER_ENHANCE_METHODS.map((m) => ({ value: m.id, label: renderLabel(m.label) })) },
              { group: t`On the server`, items: SERVER_ENHANCE_METHODS.map((m) => ({ value: m.id, label: renderLabel(m.label) })) },
            ]}
          />
        )}
      </Group>
      {prefs.enhance !== 'off' && (
        <MultiSelect
          label={t`Don't enhance`}
          description={t`Chapters whose file has one of these qualities are shown as they are. A digital volume is usually clean already.`}
          placeholder={t`Every quality is enhanced`}
          value={prefs.enhanceSkipTiers}
          onChange={(value) => set({ enhanceSkipTiers: value as ReaderPrefs['enhanceSkipTiers'] })}
          data={ENHANCE_SKIP_TIERS.map((tier) => ({ value: tier.value, label: renderLabel(tier.label) }))}
        />
      )}
      {prefs.enhance !== 'off' && isServerMethod(method) && (
        <Choice
          label={t`Fallback`}
          description={t`Shown on this device until the server's page is ready, and whenever the server can't be used.`}
          value={prefs.enhanceFallback}
          onChange={(value) => set({ enhanceFallback: value as ReaderPrefs['enhanceFallback'] })}
          data={ENHANCE_FALLBACKS.map((f) => ({ value: f.value, label: renderLabel(f.label) }))}
        />
      )}
      {prefs.enhance !== 'off' && isServerMethod(method) && (
        <Choice
          label={t`Upscale progress`}
          description={t`How a page waiting for the server shows it while the reader's bars are hidden.`}
          value={prefs.enhanceProgress}
          onChange={(value) => set({ enhanceProgress: value as ReaderPrefs['enhanceProgress'] })}
          data={ENHANCE_PROGRESS_STYLES.map((style) => ({ value: style.value, label: renderLabel(style.label) }))}
        />
      )}
      {prefs.enhance !== 'off' && isServerMethod(method) && (
        <Switch
          size="sm"
          label={t`Whole chapter`}
          description={t`The server keeps working through every page of the open chapter, not only the next few, so fast stretches don't catch up with it. Pages left when you leave the chapter are cancelled.`}
          checked={prefs.enhanceWholeChapter}
          onChange={(e) => set({ enhanceWholeChapter: e.currentTarget.checked })}
        />
      )}

      <Switch
        size="sm"
        label={t`Crop borders`}
        description={t`Not in Continuous layout.`}
        checked={prefs.cropBorders}
        onChange={(e) => set({ cropBorders: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Open webtoon chapters in Continuous layout`}
        description={t`When most pages are very tall.`}
        checked={prefs.autoWebtoon}
        onChange={(e) => set({ autoWebtoon: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Advance to the next chapter at the end`}
        description={t`In Continuous the next chapter follows below the last page; chapters missing in between still stop it.`}
        checked={prefs.autoNextChapter}
        onChange={(e) => set({ autoNextChapter: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={
          <>
            {t`Skip the recap of the previous chapter`}
            <NewSettingPill id="skip-recap" />
          </>
        }
        description={t`Continuous layout only. Off shows a Skip recap button instead.`}
        checked={prefs.autoSkipRecap}
        onChange={(e) => set({ autoSkipRecap: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={
          <>
            {t`Hide credit pages`}
            <NewSettingPill id="hide-credit-pages" />
          </>
        }
        description={t`Leave out credit and recruitment pages that repeat at the start or end of chapters.`}
        checked={prefs.hideCredits}
        onChange={(e) => set({ hideCredits: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={
          <>
            {t`Progress rail`}
            <NewSettingPill id="progress-rail" />
          </>
        }
        description={t`Continuous layout only. A bar down the right edge you can drag to move through the chapter.`}
        checked={prefs.progressRail}
        onChange={(e) => set({ progressRail: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={
          <>
            {t`Adaptive scrolling`}
            <NewSettingPill id="adaptive-scrolling" />
          </>
        }
        description={t`In Continuous, screen turns try to keep panels and their dialogue together.`}
        checked={prefs.adaptiveScroll ?? true}
        onChange={(e) => set({ adaptiveScroll: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={
          <>
            {t`Tap zones`}
            <NewSettingPill id="tap-zone-layouts" />
          </>
        }
        description={t`Paged layouts turn the page from the left and right edges. Continuous scrolls from the top and bottom.`}
        checked={prefs.tapZones}
        onChange={(e) => set({ tapZones: e.currentTarget.checked })}
      />
      {prefs.tapZones && <TapZoneSettings prefs={prefs} onPrefs={set} vertical={prefs.mode === 'vertical'} preview />}
      <Switch
        size="sm"
        label={t`Show page number`}
        checked={prefs.showPageNumber}
        onChange={(e) => set({ showPageNumber: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Keep the screen awake while reading`}
        description={t`Needs HTTPS or localhost.`}
        checked={prefs.keepAwake}
        onChange={(e) => set({ keepAwake: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Flash the chapter name on chapter change`}
        checked={prefs.chapterBanner}
        onChange={(e) => set({ chapterBanner: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Show notes beside the page when there is room`}
        checked={prefs.notesBeside}
        onChange={(e) => set({ notesBeside: e.currentTarget.checked })}
      />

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
            <Trans>Delete profile</Trans>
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
            disabled={!fixed && name.trim().length === 0}
            onClick={() => onSubmit({ name: name.trim(), prefs, seriesTypes: types })}
          >
            {submitLabel}
          </Button>
        </Group>
      </div>
    </Stack>
  )
}
