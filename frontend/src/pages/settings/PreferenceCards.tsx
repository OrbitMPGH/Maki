import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { Button, Group, SegmentedControl, Switch } from '@mantine/core'
import { IconLayoutDashboard } from '../../lib/icons'
import { SettingsSection } from './SettingsSection'
import { ContentRatingCards } from '../../components/ContentRatingCards'
import { useApplyLanguage, useLanguageOptions } from '../../components/ui/language'
import {
  useDiscoverSettings,
  useMetadataSettings,
  useSaveDiscoverSettings,
  useSaveTitleLanguage,
  useSaveUiSettings,
  useUiSettings,
  type ContentRating,
  type UiSettings,
} from '../../api/hooks'
import { AppearancePicker } from '../../components/AppearancePicker'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingSelect } from '../../components/settings/SettingControls'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { motionDefault, useMotionPref, type MotionPref } from '../../lib/motionPrefs'
import { A11Y_DEFAULTS, setA11yPref, useA11yPref, useReduceMotion, type A11yPrefs } from '../../lib/a11yPrefs'
import { useFullWidthSeriesPage } from '../../lib/seriesPageWidth'

export function DiscoverSection() {
  const { data: settings } = useDiscoverSettings()
  const { mutateAsync } = useSaveDiscoverSettings({ silent: true })
  const rating = useInstantSave<ContentRating>({
    value: settings?.maxContentRating ?? 'erotica',
    save: (next) => mutateAsync(next),
  })

  return (
    <SettingsSection
      id="discover-rating"
      title={<Trans>Content rating</Trans>}
      description={<Trans>The most explicit rating shown outside your own library.</Trans>}
      cue={rating.cue}
    >
      <ContentRatingCards value={rating.value} onChange={rating.change} disabled={!settings} />
    </SettingsSection>
  )
}

/**
 * Which language the interface is drawn in.
 *
 * Sits directly above Title language because the two get confused, and the copy on both cards
 * exists to separate them: this one is the language of the app, that one is the language of the
 * metadata. Wanting Japanese titles inside a Swedish interface is ordinary, so neither derives from
 * the other.
 *
 * Server-stored, unlike Appearance: a translation is the sort of thing somebody wants on every
 * device they read on, not a per-browser choice. `localStorage` still holds a copy, but only so the
 * first paint does not have to wait for the settings round trip.
 */
export function LanguageSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const options = useLanguageOptions()
  const apply = useApplyLanguage({ silent: true })
  const language = useInstantSave({ value: ui?.language ?? '', save: (next) => apply?.(next) })

  return (
    <SettingsSection id="language" title={<Trans>Language</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          label={t`Interface language`}
          hint={t`Translations are machine-made and may be incomplete.`}
          cue={language.cue}
          disabled={!apply}
          control={<SettingSelect data={options} value={language.value} onChange={language.change} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/**
 * Which language series titles are shown in.
 *
 * Deliberately display-only: it never touches `Series.Title`, which is what the folder on disk and
 * every file in it are named after, so one person's preference cannot rename another's library.
 * The visible cost is that sorting still follows the canonical (English) title.
 */
export function TitleLanguageSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const saveTitleLanguage = useSaveTitleLanguage()

  // The languages MangaBaka actually tags primary titles with, plus "native" for the
  // original-script title, which carries no code of its own.
  const options = [
    { value: '', label: t`English (MangaBaka default)` },
    { value: 'native', label: t`Original script` },
    { value: 'ja', label: t`Japanese` },
    { value: 'ko', label: t`Korean` },
    { value: 'zh', label: t`Chinese` },
    { value: 'es', label: t`Spanish` },
    { value: 'fr', label: t`French` },
    { value: 'de', label: t`German` },
    { value: 'it', label: t`Italian` },
    { value: 'pt-br', label: t`Portuguese (Brazil)` },
    { value: 'ru', label: t`Russian` },
  ]

  // Stored as an ordered list, and English is appended as the fallback so a series with no title in
  // the chosen language reads as English rather than as whatever the provider happened to list.
  const language = useInstantSave({ value: ui?.titleLanguage ?? '', save: saveTitleLanguage })

  return (
    <SettingsSection id="title-language" title={<Trans>Title language</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          label={t`Title language`}
          hint={t`Folders and file names keep the English title.`}
          cue={language.cue}
          disabled={!ui}
          control={
            <SettingSelect
              data={options}
              value={language.value.split(',')[0] ?? ''}
              onChange={(next) => language.change(next === '' ? '' : `${next},en`)}
            />
          }
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/**
 * Where a library cover shows reading progress: the ring round the status disc, or on the progress
 * bar over the downloaded share. Server-stored like the start page, because "auto" is decided from
 * how this user reads, not from the device they are on.
 */
export function SeriesCardsSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { mutateAsync } = useSaveUiSettings({ silent: true })
  const progress = useInstantSave<NonNullable<UiSettings['cardProgress']>>({
    value: ui?.cardProgress ?? 'auto',
    save: (cardProgress) => mutateAsync({ cardProgress }),
  })

  return (
    <SettingsSection id="series-cards" title={<Trans>Series cards</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          label={t`Reading progress`}
          hint={
            ui?.cardProgressAuto === 'reading' ? (
              <Trans>Automatic is using Bar, since you have read in Maki's reader on at least 3 days in the last 30.</Trans>
            ) : (
              <Trans>Automatic switches to Bar once you have read in Maki's reader on 3 days in the last 30.</Trans>
            )
          }
          cue={progress.cue}
          disabled={!ui}
          control={
            <SegmentedControl
              data={[
                { value: 'auto', label: t`Automatic` },
                { value: 'downloads', label: t`Ring` },
                { value: 'reading', label: t`Bar` },
              ]}
              value={progress.value}
              onChange={(next) => progress.change(next as typeof progress.value)}
            />
          }
        />
      </SettingsRows>
    </SettingsSection>
  )
}

export function SeriesPageSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { mutateAsync } = useSaveUiSettings({ silent: true })
  const [fullWidth, setFullWidth] = useFullWidthSeriesPage()
  const width = useInstantSave({ value: fullWidth, save: setFullWidth })
  const related = useInstantSave({
    value: ui?.seriesSections?.related !== false,
    save: (next) => mutateAsync({ seriesSections: { related: next } }),
  })
  const similar = useInstantSave({
    value: ui?.seriesSections?.similar !== false,
    save: (next) => mutateAsync({ seriesSections: { similar: next } }),
  })

  return (
    <SettingsSection id="series-page" title={<Trans>Series page</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          settingId="series-page-width"
          label={t`Full-width series page`}
          hint={t`This device only.`}
          cue={width.cue}
          changed={width.value}
          onReset={() => width.change(false)}
          control={<Switch checked={width.value} onChange={(e) => width.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          label={t`Related series`}
          cue={related.cue}
          disabled={!ui}
          control={<Switch checked={related.value} onChange={(e) => related.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          label={t`More like this`}
          hint={t`Needs semantic search.`}
          cue={similar.cue}
          disabled={!ui}
          control={<Switch checked={similar.value} onChange={(e) => similar.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/**
 * Which page "/" opens on, whether Home exists at all, and the way into the page layout editors. The
 * sections themselves are arranged on Home and Discover, in their edit mode, rather than from a list
 * here. Server-stored, unlike Appearance, so it follows the user across devices.
 */
export function HomeSectionsSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { data: metadata } = useMetadataSettings()
  const { mutateAsync } = useSaveUiSettings({ silent: true })
  const discoverAvailable = Boolean(metadata?.dumpPresent)
  const storedStart = ui?.startPage ?? 'home'

  const startPage = useInstantSave<UiSettings['startPage']>({
    value: storedStart,
    save: (next) => mutateAsync({ startPage: next }),
  })
  // Without Home the server moves a start page of Home to Library, so turning Home back on, by Undo
  // above all, sends the start page it had along. One chosen in the meantime stays.
  const home = useInstantSave({
    value: { enabled: ui?.homeLayout.enabled ?? true, startPage: storedStart },
    save: ({ enabled, startPage: next }) =>
      mutateAsync({ homeLayout: { enabled }, ...(enabled && storedStart === 'library' && { startPage: next }) }),
  })
  const homeEnabled = home.value.enabled

  return (
    <SettingsSection id="home-screen" title={<Trans>Start page &amp; Home</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          label={t`Start page`}
          cue={startPage.cue}
          disabled={!ui}
          control={
            <SegmentedControl
              data={[
                // Disabled rather than hidden, mirroring how the nav drops these tabs: offering a
                // choice that silently degrades to somewhere else is worse than saying why it's out.
                { value: 'home', label: t`Home`, disabled: !homeEnabled },
                { value: 'library', label: t`Library` },
                { value: 'discover', label: t`Discover`, disabled: !discoverAvailable },
              ]}
              value={startPage.value}
              onChange={(next) => startPage.change(next as UiSettings['startPage'])}
            />
          }
        />
        <SettingRow
          label={t`Show the Home page`}
          cue={home.cue}
          disabled={!ui}
          control={
            <Switch
              checked={homeEnabled}
              onChange={(e) => home.change({ enabled: e.currentTarget.checked, startPage: storedStart })}
            />
          }
        />
      </SettingsRows>
      <SettingsRowsBlock>
        <Group gap="xs">
          <Button
            component={Link}
            to="/home?edit=1"
            variant="default"
            leftSection={<IconLayoutDashboard size={16} />}
            disabled={!homeEnabled}
          >
            <Trans>Edit Home layout</Trans>
          </Button>
          {discoverAvailable && (
            <Button
              component={Link}
              to="/discover?edit=1"
              variant="default"
              leftSection={<IconLayoutDashboard size={16} />}
            >
              <Trans>Edit Discover layout</Trans>
            </Button>
          )}
        </Group>
      </SettingsRowsBlock>
    </SettingsSection>
  )
}

export function AppearanceSection() {
  return (
    <SettingsSection
      id="appearance"
      title={<Trans>Appearance</Trans>}
      description={<Trans>Saved on this device only.</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsBlock>
        <AppearancePicker />
      </SettingsRowsBlock>
      <MotionRows />
    </SettingsSection>
  )
}

/** The cover only flies inside a page transition, so it greys out when transitions are off. Fast mode
 * paces every animation (the `--dur-*` tokens, overlays, page motion), so it stands on its own.
 * Reduce motion, from the OS or chosen here, turns the other three off. */
function MotionRows() {
  const { t } = useLingui()
  const [choice] = useA11yPref('reduceMotion')
  const reduced = useReduceMotion()
  const reduce = useInstantSave<A11yPrefs['reduceMotion']>({
    value: choice,
    save: (next) => setA11yPref('reduceMotion', next),
  })
  const transitions = useMotionRow('pageTransitions')
  const covers = useMotionRow('coverMorph')
  const fast = useMotionRow('fastMotion')
  const off =
    reduced && (choice === 'system' ? t`Off while your device asks for reduced motion.` : t`Off while motion is reduced.`)

  return (
    <SettingsRows>
      <SettingRow
        settingId="reduce-motion"
        label={t`Reduce motion`}
        cue={reduce.cue}
        changed={reduce.value !== A11Y_DEFAULTS.reduceMotion}
        onReset={() => reduce.change(A11Y_DEFAULTS.reduceMotion)}
        control={
          <SegmentedControl
            data={[
              { value: 'system', label: t`Match system` },
              { value: 'always', label: t`Always` },
            ]}
            value={reduce.value}
            onChange={(next) => reduce.change(next as A11yPrefs['reduceMotion'])}
          />
        }
      />
      <SettingRow label={t`Page transitions`} disabled={off} {...transitions.row} />
      <SettingRow
        label={t`Moving covers`}
        disabled={off || (!transitions.on && t`Needs page transitions.`)}
        {...covers.row}
      />
      <SettingRow label={t`Faster animations`} disabled={off} {...fast.row} />
    </SettingsRows>
  )
}

/** One motion switch, kept on this device. */
function useMotionRow(pref: MotionPref) {
  const [stored, setStored] = useMotionPref(pref)
  const { value, change, cue } = useInstantSave({ value: stored, save: setStored })
  const byDefault = motionDefault(pref)
  return {
    on: value,
    row: {
      cue,
      changed: value !== byDefault,
      onReset: () => change(byDefault),
      control: <Switch checked={value} onChange={(e) => change(e.currentTarget.checked)} />,
    },
  }
}
