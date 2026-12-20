import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { Trans, useLingui } from '@lingui/react/macro'
import { Button, Group, Select, Stack, Switch, Text } from '@mantine/core'
import { IconLayoutDashboard } from '../../lib/icons'
import { SettingsSection, useNotifySettingsSaved } from './SettingsSection'
import { ContentRatingCards } from '../../components/ContentRatingCards'
import { useApplyLanguage, useLanguageOptions } from '../../components/ui/language'
import {
  useDiscoverSettings, useMetadataSettings, useSaveDiscoverSettings, useSaveUiSettings, useUiSettings, type SeriesSections, type UiSettings,
} from '../../api/hooks'
import { AppearancePicker } from '../../components/AppearancePicker'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { useMotionPref } from '../../lib/motionPrefs'
import { setA11yPref, useA11yPref, useReduceMotion } from '../../lib/a11yPrefs'
import { useFullWidthSeriesPage } from '../../lib/seriesPageWidth'
import { useNewControlMark } from './newSettings'
import { ChoiceField } from '../../components/settings/SettingsPrimitives'

export function DiscoverSection() {
  const { data: settings } = useDiscoverSettings()
  const save = useSaveDiscoverSettings()
  return (
    <SettingsSection
      id="discover-rating" title={<Trans>Content rating</Trans>}
      description={<Trans>The most explicit rating shown outside your own library.</Trans>} savedAt={save.isSuccess ? save.submittedAt : 0}
    >
      <ContentRatingCards value={settings?.maxContentRating ?? 'erotica'} onChange={(rating) => save.mutate(rating)} disabled={!settings} />
    </SettingsSection>
  )
}

function useUiPatch(): { patch: ((patch: Partial<UiSettings>) => void) | null; savedAt: number } {
  const { data: ui } = useUiSettings()
  const save = useSaveUiSettings()
  const queryClient = useQueryClient()
  const notifySaved = useNotifySettingsSaved()
  const savedAt = save.isSuccess ? save.submittedAt : 0
  if (!ui) return { patch: null, savedAt }
  return {
    patch: (patch) => { const current = queryClient.getQueryData<UiSettings>(['settings', 'ui']) ?? ui; save.mutate({ ...current, ...patch }, { onSuccess: notifySaved }) },
    savedAt,
  }
}

function StartPageSelect() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { patch } = useUiPatch()
  const { data: metadata } = useMetadataSettings()
  const discoverAvailable = Boolean(metadata?.dumpPresent)
  const homeEnabled = ui?.homeLayout.enabled ?? true
  return (
    <ChoiceField label={t`Start page`} mb="md" ariaLabel={t`Start page`} data={[
      { value: 'home', label: t`Home`, disabled: !homeEnabled }, { value: 'library', label: t`Library` }, { value: 'discover', label: t`Discover`, disabled: !discoverAvailable },
    ]} value={ui?.startPage ?? 'home'} onChange={(value) => patch?.({ startPage: value as UiSettings['startPage'] })} disabled={!patch} />
  )
}

export function LanguageSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const options = useLanguageOptions()
  const apply = useApplyLanguage()
  return (
    <SettingsSection id="language" title={<Trans>Language</Trans>}>
      <Select
        aria-label={t`Interface language`}
        data={options}
        value={ui?.language ?? ''}
        onChange={(value) => value !== null && apply?.(value)}
        disabled={!apply}
        allowDeselect={false}
        maw={260}
      />
      <Text size="xs" c="var(--ink-3)" mt="sm"><Trans>Translations are machine-made and may be incomplete.</Trans></Text>
    </SettingsSection>
  )
}

export function TitleLanguageSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { patch, savedAt } = useUiPatch()
  const options = [
    { value: '', label: t`English (MangaBaka default)` }, { value: 'native', label: t`Original script` }, { value: 'ja', label: t`Japanese` }, { value: 'ko', label: t`Korean` },
    { value: 'zh', label: t`Chinese` }, { value: 'es', label: t`Spanish` }, { value: 'fr', label: t`French` }, { value: 'de', label: t`German` },
    { value: 'it', label: t`Italian` }, { value: 'pt-br', label: t`Portuguese (Brazil)` }, { value: 'ru', label: t`Russian` },
  ]
  const stored = ui?.titleLanguage ?? ''
  const primary = stored.split(',')[0] ?? ''
  return (
    <SettingsSection id="title-language" title={<Trans>Title language</Trans>} description={<Trans>Folders and file names keep the English title.</Trans>} savedAt={savedAt}>
      <Select
        aria-label={t`Title language`}
        data={options}
        value={primary}
        onChange={(value) =>
          patch?.({ titleLanguage: !value || value === 'en' ? '' : `${value},en` })
        }
        disabled={!patch}
        allowDeselect={false}
        maw={260}
      />
    </SettingsSection>
  )
}

export function SeriesCardsSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { patch, savedAt } = useUiPatch()
  return (
    <SettingsSection id="series-cards" title={<Trans>Series cards</Trans>} savedAt={savedAt}>
      <div>
        <ChoiceField label={t`Reading progress`} ariaLabel={t`Reading progress`} data={[{ value: 'auto', label: t`Automatic` }, { value: 'downloads', label: t`Ring` }, { value: 'reading', label: t`Bar` },]} value={ui?.cardProgress ?? 'auto'} onChange={(value) => patch?.({ cardProgress: value as UiSettings['cardProgress'] })} disabled={!patch} />
        <Text size="sm" c="var(--ink-3)" mt="xs">
          {ui?.cardProgressAuto === 'reading' ? (<Trans>Automatic is using Bar, since you have read in Maki's reader on at least 3 days in the last 30.</Trans>) : (<Trans>Automatic switches to Bar once you have read in Maki's reader on 3 days in the last 30.</Trans>)}
        </Text>
      </div>
    </SettingsSection>
  )
}

export function SeriesPageSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { patch, savedAt } = useUiPatch()
  const [fullWidth, setFullWidth] = useFullWidthSeriesPage()
  const [localSavedAt, setLocalSavedAt] = useState(0)
  const fullWidthMark = useNewControlMark('series-page-width')
  const sections = ui?.seriesSections
  const related = sections?.related !== false
  const similar = sections?.similar !== false
  const write = (next: Partial<SeriesSections>) => patch?.({ seriesSections: { related, similar, ...next } })
  return (
    <SettingsSection id="series-page" title={<Trans>Series page</Trans>} savedAt={Math.max(savedAt, localSavedAt)}>
      <Stack gap="sm">
        <div id="setting-series-page-width" {...fullWidthMark}>
          <Switch
            label={ <>{t`Full-width series page`}<NewSettingPill id="series-page-width" /></>} description={t`This device only.`} checked={fullWidth}
            onChange={(e) => { setFullWidth(e.currentTarget.checked); setLocalSavedAt(Date.now()) }}
          />
        </div>
        <Switch checked={related} disabled={!patch} onChange={(e) => write({ related: e.currentTarget.checked })} label={t`Related series`} />
        <Switch checked={similar} disabled={!patch} onChange={(e) => write({ similar: e.currentTarget.checked })} label={t`More like this`} description={t`Needs semantic search.`} />
      </Stack>
    </SettingsSection>
  )
}

export function HomeSectionsSection() {
  const { t } = useLingui()
  const { data: ui } = useUiSettings()
  const { data: metadata } = useMetadataSettings()
  const { patch, savedAt } = useUiPatch()
  const homeEnabled = ui?.homeLayout.enabled ?? true
  const discoverAvailable = Boolean(metadata?.dumpPresent)
  return (
    <SettingsSection id="home-screen" title={<Trans>Start page &amp; Home</Trans>} savedAt={savedAt}>
      <StartPageSelect />
      <Switch
        checked={homeEnabled} disabled={!patch || !ui}
        onChange={(e) => ui && patch?.({ homeLayout: { ...ui.homeLayout, enabled: e.currentTarget.checked } }) } label={t`Show the Home page`}
      />
      <Group gap="xs" mt="md">
        <Button component={Link} to="/home?edit=1" variant="default" leftSection={<IconLayoutDashboard size={16} />} disabled={!homeEnabled}><Trans>Edit Home layout</Trans></Button>
        {discoverAvailable && (
          <Button component={Link} to="/discover?edit=1" variant="default" leftSection={<IconLayoutDashboard size={16} />}><Trans>Edit Discover layout</Trans></Button>
        )}
      </Group>
    </SettingsSection>
  )
}

export function AppearanceSection() {
  return (
    <SettingsSection id="appearance" title={<Trans>Appearance</Trans>} description={<Trans>Saved on this device only.</Trans>}>
      <Stack gap={14}> <AppearancePicker /> <MotionSwitches /> </Stack>
    </SettingsSection>
  )
}

function MotionSwitches() {
  const { t } = useLingui()
  const notifySaved = useNotifySettingsSaved()
  const [transitions, setTransitions] = useMotionPref('pageTransitions')
  const [covers, setCovers] = useMotionPref('coverMorph')
  const [fast, setFast] = useMotionPref('fastMotion')
  const [reduceChoice] = useA11yPref('reduceMotion')
  const reduced = useReduceMotion()
  const reduceMark = useNewControlMark('reduce-motion')
  return (
    <div>
      <span className="appearance-picker-label"><Trans>Motion</Trans></span>
      <Stack gap="sm">
        <div id="setting-reduce-motion" {...reduceMark}>
          <ChoiceField label={ <>{t`Reduce motion`}<NewSettingPill id="reduce-motion" /></>} ariaLabel={t`Reduce motion`} data={[{ value: 'system', label: t`Match system` }, { value: 'always', label: t`Always` },]} value={reduceChoice} onChange={(value) => {
                setA11yPref('reduceMotion', value as 'system' | 'always')
                notifySaved()
              }} />
        </div>
        <Switch checked={transitions && !reduced} disabled={reduced} onChange={(e) => { setTransitions(e.currentTarget.checked); notifySaved() }} label={t`Page transitions`} />
        <Switch
          checked={transitions && covers && !reduced} disabled={reduced || !transitions} onChange={(e) => { setCovers(e.currentTarget.checked); notifySaved() }}
          label={t`Moving covers`}
        />
        <Switch checked={fast && !reduced} disabled={reduced} onChange={(e) => { setFast(e.currentTarget.checked); notifySaved() }} label={t`Faster animations`} />
        {reduced && reduceChoice === 'system' && (<Text size="sm" c="var(--ink-3)"><Trans>Your device asks for reduced motion, so these stay off.</Trans></Text>)}
      </Stack>
    </div>
  )
}
