import { useEffect, useRef, useState, type ReactNode } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ActionIcon, MultiSelect, Select, Switch, Text, TextInput } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { IconBooks, IconListDetails, IconSend, IconTrash } from '../../lib/icons'
import { SettingsSection } from './SettingsSection'
import { useAuth } from '../../auth/AuthProvider'
import { useKavitaUser, useSetKavitaUser, useUsers } from '../../api/auth'
import {
  useConnectionSettings,
  useSaveScrobbleSettings,
  useImportLists,
  useImportListSettings,
  useSaveImportListSettings,
  useKavitaLibraries,
  useScrobbleSettings,
  useScrobbleStatus,
  type ScrobbleConnection,
  type ScrobbleSecret,
  type ScrobbleSettings,
} from '../../api/hooks'
import { useNeedsYou } from '../../api/needsYou'
import { formatTime } from '../../format'
import { entriesWaiting } from '../../lib/importLists'
import { useDrillPages } from '../../components/ui/DrillPanel'
import { MetadataSiteIcon } from '../../components/MetadataSiteIcon'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { SettingsSummary } from './SettingsGroup'
import { MetaList } from '../../components/ui/MetaList'
import { MonoValue } from '../../components/ui/MonoValue'
import { relativeTime } from '../../components/ui/time'
import {
  SettingsRow,
  SettingsRows,
  type RowStatus,
} from '../../components/settings/SettingsRow'
import { SettingRow } from '../../components/settings/SettingRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { useWaitingFields } from '../../components/settings/useWaitingFields'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { ImportListsSection } from '../../components/ImportListsSection'
import { TrackerSyncControls } from '../../components/TrackerSyncControls'
import { ConnectionSettingsCard, type SaveGroup } from '../../components/ConnectionSettingsCard'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { Tooltip } from '../../components/ui/Tooltip'

/**
 * Fields of the record this form does not save: the Kavita card saves the library filter, plan to
 * read saves at once, and the rest describes the server, not the form.
 */
const NOT_IN_FORM = new Set<keyof ScrobbleSettings>([
  'libraryIds',
  'libraryNames',
  'planToRead',
  'aniListClientSecretSet',
  'malClientSecretSet',
  'isAdmin',
])

/** What the form changes in the record, by key. */
function scrobbleChanges(form: ScrobbleSettings, data: ScrobbleSettings): Partial<ScrobbleSettings> {
  const keys = (Object.keys(form) as (keyof ScrobbleSettings)[]).filter(
    (key) => !NOT_IN_FORM.has(key) && JSON.stringify(form[key] ?? null) !== JSON.stringify(data[key] ?? null),
  )
  return Object.fromEntries(keys.map((key) => [key, form[key]]))
}

/** The tracker a field of the record belongs to, by the start of its key. */
const TRACKER_FIELDS = {
  aniList: 'AniList',
  mal: 'MyAnimeList',
  mangaBaka: 'MangaBaka',
  kitsu: 'Kitsu',
  mangaUpdates: 'MangaUpdates',
}

/** The site whose mark a tracker's row carries. */
const TRACKER_SITES: Record<string, { site: string; monogram: string }> = {
  anilist: { site: 'anilist', monogram: 'AL' },
  mal: { site: 'myanimelist', monogram: 'MAL' },
  mangabaka: { site: 'mangabaka', monogram: 'MB' },
  kitsu: { site: 'kitsu', monogram: 'KI' },
  mangaupdates: { site: 'mangaupdates', monogram: 'MU' },
}

type TrackerPage = 'main' | 'send'
const TRACKER_PARENTS: Record<TrackerPage, TrackerPage> = { main: 'main', send: 'main' }

/** The cards only show connection state; the live sync log polls faster on the Scrobble page. */
const SETTINGS_STATUS_POLL_MS = 30_000

export function ScrobbleSection() {
  const { t } = useLingui()
  const { trackerStatus, trackerSummary, trackerNote } = useTrackerText()
  const { data } = useScrobbleSettings()
  const { data: waiting } = useNeedsYou('scrobble')
  const signedOut = new Set((waiting ?? []).filter((e) => e.kind === 'tracker-signed-out').map((e) => e.facts.tracker))
  const pages = useDrillPages<TrackerPage>('main', TRACKER_PARENTS)
  const { data: status } = useScrobbleStatus(SETTINGS_STATUS_POLL_MS)
  const save = useSaveScrobbleSettings({ silent: true })
  const { mutateAsync } = useSaveScrobbleSettings({ atOnce: true })
  const planToRead = useInstantSave({
    value: data?.planToRead ?? false,
    save: (checked) => mutateAsync({ planToRead: checked }),
  })
  const [form, setForm] = useState<ScrobbleSettings | null>(null)
  const [open, setOpen] = useState<string | null>(null)

  // Untouched fields follow the server, so plan to read saving beside them, or another tab, leaves
  // nothing here that reads as an edit.
  const seeded = useRef<ScrobbleSettings>(undefined)
  useEffect(() => {
    if (!data) return
    const base = seeded.current
    seeded.current = data
    setForm((current) => (current ? { ...data, ...(base && scrobbleChanges(current, base)) } : data))
  }, [data])

  // The app registrations and interval belong to the instance. The server returns them as null to
  // anyone else and drops them on save, so a non-admin never sees the inputs.
  const isAdmin = data?.isAdmin ?? false

  const conn = (service: string) => status?.connections.find((c) => c.service === service)

  const set = (patch: Partial<ScrobbleSettings>) =>
    setForm((f) => (f ? { ...f, ...patch } : f))
  // Removing a stored secret is part of the card's Save, like any other change, and Discard keeps it.
  const clearSecret = (
    secret: ScrobbleSecret,
    flag: 'mangaBakaTokenSet' | 'kitsuPasswordSet' | 'mangaUpdatesPasswordSet' | 'aniListClientSecretSet' | 'malClientSecretSet',
  ) =>
    setForm((f) => (f ? { ...f, [secret]: null, [flag]: false, clearSecrets: [...(f.clearSecrets ?? []), secret] } : f))
  const removeSaved = (label: string, onClear: () => void) => (
    <Tooltip label={label}>
      <ActionIcon variant="subtle" color="var(--neutral)" size="sm" aria-label={label} onClick={onClear}>
        <IconTrash size={16} />
      </ActionIcon>
    </Tooltip>
  )
  // The app secrets' flags come from the server, less one removed in this form.
  const appSecretSaved = (secret: 'aniListClientSecret' | 'malClientSecret') =>
    !!data?.[`${secret}Set`] && !form?.clearSecrets?.includes(secret)
  const changes = form && data ? scrobbleChanges(form, data) : {}
  const changed = [...Object.keys(changes).filter((key) => key !== 'clearSecrets'), ...(changes.clearSecrets ?? [])]
  const unsaved = [
    ...Object.entries(TRACKER_FIELDS)
      .filter(([start]) => changed.some((key) => key.startsWith(start)))
      .map(([, name]) => name),
    ...(changed.includes('intervalMinutes') ? [t`Sync interval (minutes)`] : []),
  ]

  const origin = window.location.origin

  const row = (service: string, label: string, needsApp: boolean, fields: ReactNode) => {
    const connection = conn(service)
    return (
      <SettingsRow
        key={service}
        icon={<MetadataSiteIcon {...TRACKER_SITES[service]} size={18} />}
        title={label}
        note={trackerNote(connection, status?.lastSyncAt)}
        status={trackerStatus(connection, needsApp && isAdmin, signedOut.has(service))}
        summary={trackerSummary(connection, needsApp, isAdmin)}
        opened={open === service}
        onToggle={() => setOpen((current) => (current === service ? null : service))}
      >
        {fields}
        <TrackerSyncControls service={service} label={label} connection={connection} />
      </SettingsRow>
    )
  }

  return (
    <SettingsSection
      id="scrobbling"
      title={<Trans>Trackers</Trans>}
      dirty={unsaved.length > 0}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        save.reset()
        setForm(data ?? null)
      }}
      onSave={() => {
        const sent = form
        if (!sent) return
        // What was typed on while it saved still waits.
        save.mutate(changes, { onSuccess: (stored) => setForm((now) => ({ ...stored, ...(now && scrobbleChanges(now, sent)) })) })
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsDrill page={pages.page} depth={pages.depth}>
        {pages.page === 'main' && (
          <SettingsRows>
            {row(
              'anilist',
              'AniList',
              true,
              isAdmin && (
                <>
                  <Text size="xs" c="var(--ink-3)">
                    <Trans>
                      Create an API client at anilist.co/settings/developer with redirect URL{' '}
                      <MonoValue value={`${origin}/api/v1/scrobble/oauth/anilist`} copy wrap />
                    </Trans>
                  </Text>
                  <div className="settings-field-grid" data-pairs>
                    <TextInput
                      label={t`Client ID`}
                      autoComplete="off"
                      value={form?.aniListClientId ?? ''}
                      onChange={(e) => set({ aniListClientId: e.currentTarget.value })}
                    />
                    <TextInput
                      label={t`Client secret`}
                      type="password"
                      autoComplete="new-password"
                      placeholder={appSecretSaved('aniListClientSecret') ? t`Saved` : undefined}
                      rightSection={
                        appSecretSaved('aniListClientSecret')
                          ? removeSaved(t`Remove the saved client secret`, () => clearSecret('aniListClientSecret', 'aniListClientSecretSet'))
                          : undefined
                      }
                      rightSectionPointerEvents="all"
                      value={form?.aniListClientSecret ?? ''}
                      onChange={(e) => set({ aniListClientSecret: e.currentTarget.value || null })}
                    />
                  </div>
                </>
              ),
            )}
            {row(
              'mal',
              'MyAnimeList',
              true,
              isAdmin && (
                <>
                  <SettingsHelp>
                    <Trans>
                      Create an API client at myanimelist.net/apiconfig (App Type: web) with redirect URL{' '}
                      <MonoValue value={`${origin}/api/v1/scrobble/oauth/mal`} copy wrap />
                    </Trans>
                  </SettingsHelp>
                  <div className="settings-field-grid" data-pairs>
                    <TextInput
                      label={t`Client ID`}
                      autoComplete="off"
                      value={form?.malClientId ?? ''}
                      onChange={(e) => set({ malClientId: e.currentTarget.value })}
                    />
                    <TextInput
                      label={t`Client secret`}
                      type="password"
                      autoComplete="new-password"
                      placeholder={appSecretSaved('malClientSecret') ? t`Saved` : undefined}
                      rightSection={
                        appSecretSaved('malClientSecret')
                          ? removeSaved(t`Remove the saved client secret`, () => clearSecret('malClientSecret', 'malClientSecretSet'))
                          : undefined
                      }
                      rightSectionPointerEvents="all"
                      value={form?.malClientSecret ?? ''}
                      onChange={(e) => set({ malClientSecret: e.currentTarget.value || null })}
                    />
                  </div>
                </>
              ),
            )}
            {row(
              'mangabaka',
              'MangaBaka',
              false,
              <TextInput
                label={t`Personal Access Token`}
                description={t`From your MangaBaka settings. No OAuth needed.`}
                type="password"
                autoComplete="new-password"
                placeholder={form?.mangaBakaTokenSet ? t`Saved` : 'mb-...'}
                rightSection={
                  form?.mangaBakaTokenSet
                    ? removeSaved(t`Remove the saved token`, () => clearSecret('mangaBakaToken', 'mangaBakaTokenSet'))
                    : undefined
                }
                rightSectionPointerEvents="all"
                value={form?.mangaBakaToken ?? ''}
                onChange={(e) => set({ mangaBakaToken: e.currentTarget.value || null })}
              />,
            )}
            {row(
              'kitsu',
              'Kitsu',
              false,
              <div className="settings-field-grid" data-pairs>
                <TextInput
                  label={t`Email`}
                  autoComplete="off"
                  value={form?.kitsuEmail ?? ''}
                  onChange={(e) => set({ kitsuEmail: e.currentTarget.value })}
                />
                <TextInput
                  label={t`Password`}
                  type="password"
                  autoComplete="new-password"
                  placeholder={form?.kitsuPasswordSet ? t`Saved` : undefined}
                  rightSection={
                    form?.kitsuPasswordSet
                      ? removeSaved(t`Remove the saved password`, () => clearSecret('kitsuPassword', 'kitsuPasswordSet'))
                      : undefined
                  }
                  rightSectionPointerEvents="all"
                  value={form?.kitsuPassword ?? ''}
                  onChange={(e) => set({ kitsuPassword: e.currentTarget.value || null })}
                />
              </div>,
            )}
            {row(
              'mangaupdates',
              'MangaUpdates',
              false,
              <div className="settings-field-grid" data-pairs>
                <TextInput
                  label={t`Username`}
                  autoComplete="off"
                  value={form?.mangaUpdatesUsername ?? ''}
                  onChange={(e) => set({ mangaUpdatesUsername: e.currentTarget.value })}
                />
                <TextInput
                  label={t`Password`}
                  type="password"
                  autoComplete="new-password"
                  placeholder={form?.mangaUpdatesPasswordSet ? t`Saved` : undefined}
                  rightSection={
                    form?.mangaUpdatesPasswordSet
                      ? removeSaved(t`Remove the saved password`, () => clearSecret('mangaUpdatesPassword', 'mangaUpdatesPasswordSet'))
                      : undefined
                  }
                  rightSectionPointerEvents="all"
                  value={form?.mangaUpdatesPassword ?? ''}
                  onChange={(e) => set({ mangaUpdatesPassword: e.currentTarget.value || null })}
                />
              </div>,
            )}
            <SettingRow
              ref={pages.rowRef('send')}
              icon={IconSend}
              label={t`Send updates`}
              disabled={!data}
              value={
                data &&
                (isAdmin
                  ? plural(data.intervalMinutes, { 1: 'Every minute', other: 'Every # minutes' })
                  : data.planToRead
                    ? t`Unread series go in as plan-to-read`
                    : t`Only series you have read`)
              }
              onOpen={() => pages.open('send')}
            />
          </SettingsRows>
        )}
        {pages.page === 'send' && (
          <SettingsRowsDrillPage title={<Trans>Send updates</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRows>
              {isAdmin && (
                <SettingRow
                  label={t`Sync interval (minutes)`}
                  control={
                    <SettingsNumberInput
                      min={5}
                      max={1440}
                      value={form?.intervalMinutes ?? 30}
                      onChange={(value) => set({ intervalMinutes: value })}
                    />
                  }
                />
              )}
              <SettingRow
                label={t`Add unread series as plan-to-read`}
                hint={t`Entries already on your lists are never changed.`}
                cue={planToRead.cue}
                disabled={!data}
                control={
                  <Switch checked={planToRead.value} onChange={(e) => planToRead.change(e.currentTarget.checked)} />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}

const backingOff = (connection: ScrobbleConnection) =>
  connection.backOffUntil != null && new Date(connection.backOffUntil).getTime() > Date.now()

/** Null for a tracker connected on its own site: there are no details here to add or correct. */
const ownDetails = (connection: ScrobbleConnection) => (connection.oAuth ? null : connection.savedDetails)

function useTrackerText() {
  const { t } = useLingui()

  /**
   * One word for where a tracker stands. `needsApp` is set for an admin looking at a tracker that
   * signs in through an API client registered on the instance (AniList, MyAnimeList).
   */
  const trackerStatus = (
    connection: ScrobbleConnection | undefined,
    needsApp: boolean,
    signedOut: boolean,
  ): RowStatus | null => {
    if (!connection) return null
    const saved = ownDetails(connection)
    if (backingOff(connection)) return { tone: 'warn', label: t`Paused` }
    if (connection.connected) return { tone: 'ok', label: t`Connected` }
    if (!connection.configured) {
      return needsApp ? { tone: 'warn', label: t`Needs a client ID` } : { tone: 'neutral', label: t`Not set up` }
    }
    if (saved === false) return { tone: 'neutral', label: t`Not set up` }
    if (saved === true) return { tone: 'danger', label: t`Can't sign in` }
    // It worked before: the same sign-in the Needs you list asks for.
    if (signedOut) return { tone: 'danger', label: t`Sign in again` }
    return { tone: 'neutral', label: t`Not connected` }
  }

  const trackerSummary = (connection: ScrobbleConnection | undefined, needsApp: boolean, isAdmin: boolean): ReactNode => {
    if (!connection) return null
    if (backingOff(connection)) {
      const when = relativeTime(connection.backOffUntil!)
      return t`The site is refusing calls. Maki tries again ${when}.`
    }
    if (connection.connected) {
      const name = connection.username
      const syncing = [
        connection.syncReading && t`Scrobbles reading`,
        connection.importProgress && t`Imports progress`,
        connection.syncRatings && t`Syncs ratings`,
        connection.animeList && connection.animeSignals && t`Anime steers recommendations`,
        connection.mangaList && t`Manga list steers recommendations`,
      ]
      return <MetaList inline items={[name && t`Signed in as ${name}`, ...(syncing.some(Boolean) ? syncing : [t`Nothing syncs`])]} />
    }
    if (!connection.configured) {
      if (!isAdmin) return t`An admin has to set this tracker up first.`
      return needsApp ? t`Nothing syncs until the API client is set up.` : t`No sign-in details saved.`
    }
    const saved = ownDetails(connection)
    if (saved === false) return t`No sign-in details saved.`
    if (saved === true) return t`The saved details were refused. Check them and save again.`
    return t`Connect your account on the Scrobble page.`
  }

  /**
   * When the last sync ran, or when it starts again. The time is of the pass over every tracker, and the server
   * writes it after a failed one too, so it says nothing about how that went.
   */
  const trackerNote = (connection: ScrobbleConnection | undefined, lastSyncAt: string | null | undefined): ReactNode => {
    if (!connection) return null
    if (backingOff(connection)) {
      const time = formatTime(connection.backOffUntil!)
      return t`Waits until ${time}`
    }
    if (!connection.connected || !lastSyncAt) return null
    if (!connection.syncReading && !connection.importProgress && !connection.syncRatings) return null
    return (
      <Trans>
        Last sync <TimeAgo value={lastSyncAt} />
      </Trans>
    )
  }

  return { trackerStatus, trackerSummary, trackerNote }
}

const splitLibraryIds = (ids: string | null | undefined) =>
  (ids ?? '').split(',').map((id) => id.trim()).filter(Boolean)

/**
 * The Kavita library filter for scrobbling, shown inside the Kavita card. Part of the scrobble
 * settings record, saved with the card's Save over the latest server copy. Stored as a comma-separated id list.
 * Ids Kavita no longer reports stay selectable, under the name it last gave them, so a library that is
 * briefly missing isn't dropped from the filter by the next save.
 */
function KavitaLibrariesField({
  value,
  onChange,
}: {
  value: string[] | null
  onChange: (ids: string[]) => void
}) {
  const { t } = useLingui()
  const { data } = useScrobbleSettings()
  const { data: kavitaConnection, isSuccess: kavitaConnectionLoaded } = useConnectionSettings<{
    url: string | null
    apiKey: string | null
  }>('kavita')
  const kavitaNotSetUp = kavitaConnectionLoaded && !(kavitaConnection?.url && kavitaConnection?.apiKey)
  const { data: kavitaLibraries, error: kavitaLibrariesError } = useKavitaLibraries(
    kavitaConnectionLoaded && !kavitaNotSetUp,
  )
  const selectedLibraries = value ?? splitLibraryIds(data?.libraryIds)
  const libraryOptions = [
    ...(kavitaLibraries ?? []).map((l) => ({ value: String(l.id), label: l.name ?? `#${l.id}` })),
    ...selectedLibraries
      .filter((id) => !(kavitaLibraries ?? []).some((l) => String(l.id) === id))
      .map((id) => ({ value: id, label: data?.libraryNames?.[id] ?? `#${id}` })),
  ]
  const kavitaLibrariesErrorMessage = kavitaLibrariesError?.message ?? null

  return (
    <MultiSelect
      mt="md"
      maw={420}
      label={t`Scrobble reading from these libraries`}
      description={kavitaNotSetUp ? t`Set up the Kavita connection above to pick libraries.` : undefined}
      placeholder={selectedLibraries.length === 0 ? t`All libraries` : undefined}
      data={libraryOptions}
      value={selectedLibraries}
      disabled={!data}
      onChange={onChange}
      error={
        kavitaLibrariesErrorMessage != null
          ? t`Could not load libraries from Kavita: ${kavitaLibrariesErrorMessage}`
          : undefined
      }
      clearable
    />
  )
}

export function KavitaCard() {
  const { t } = useLingui()
  const { data: scrobble } = useScrobbleSettings()
  const saveScrobble = useSaveScrobbleSettings()
  const { data: bound } = useKavitaUser()
  const saveOwner = useSetKavitaUser()
  const [owner, setOwner] = useState<string | null | undefined>(undefined)
  const [libraries, setLibraries] = useState<string[] | undefined>(undefined)

  const savedLibraries = splitLibraryIds(scrobble?.libraryIds)
  const ownerDirty = owner !== undefined && owner !== (bound?.userId != null ? String(bound.userId) : null)
  const librariesDirty = libraries !== undefined && libraries.join(',') !== savedLibraries.join(',')

  const extra: SaveGroup = {
    dirty: ownerDirty || librariesDirty,
    unsaved: [
      ownerDirty && t`Attribute Kavita's reading to`,
      librariesDirty && t`Scrobble reading from these libraries`,
    ].filter((name) => name !== false),
    saving: saveOwner.isPending || saveScrobble.isPending,
    commit: async () => {
      if (ownerDirty) await saveOwner.mutateAsync(owner === null ? null : Number(owner))
      if (librariesDirty) {
        const ids = libraries ?? []
        await saveScrobble.mutateAsync({ libraryIds: ids.length > 0 ? ids.join(',') : null })
      }
      setOwner(undefined)
      setLibraries(undefined)
    },
    reset: () => {
      setOwner(undefined)
      setLibraries(undefined)
    },
  }

  return (
    <ConnectionSettingsCard
      name="kavita"
      extra={extra}
      title="Kavita"
      icon={IconBooks}
      hint={t`Scans new chapters in, and what you read there counts in Maki.`}
      description={t`The API key is under User Settings, 3rd Party Clients in Kavita.`}
      fields={[
        { key: 'url', label: t`URL`, placeholder: 'http://localhost:5000' },
        { key: 'apiKey', label: t`API key`, secret: true },
        {
          key: 'pathMapFrom',
          label: t`Path as Maki sees it`,
          description: t`Only needed when Kavita sees the library under a different path, e.g. in Docker.`,
          placeholder: t`C:\\Manga (optional)`,
        },
        { key: 'pathMapTo', label: t`Path as Kavita sees it`, placeholder: t`/manga (optional)` },
      ]}
    >
      <KavitaOwnerField value={owner} onChange={setOwner} />
      <KavitaLibrariesField value={libraries ?? null} onChange={setLibraries} />
    </ConnectionSettingsCard>
  )
}

export function ImportListSettingsSection() {
  const { can } = useAuth()
  return can('Admin') ? <ImportListSettingsAdmin /> : <ImportListSettingsMember />
}

/** With the entries that wait for an answer, which they do with the lists off too. */
function ImportListsState({ children }: { children: ReactNode }) {
  const waiting = entriesWaiting(useImportLists().data)
  return (
    <MetaList
      inline
      items={[
        waiting > 0 && (
          <span key="waiting" className="settings-value" data-tone="warn">
            <Plural value={waiting} one="# waits for a decision" other="# wait for a decision" />
          </span>
        ),
        <span key="state">{children}</span>,
      ]}
    />
  )
}

function ImportListSettingsMember() {
  const query = useImportLists()
  return (
    <SettingsSection
      id="import-lists"
      title={<Trans>Import lists</Trans>}
      icon={IconListDetails}
      summary={
        <SettingsSummary query={query}>
          {() => {
            const on = query.data!.trackers.filter((tr) => tr.connected && tr.prefs.enabled).length
            return (
              <ImportListsState>
                {query.data!.enabled === false || on === 0 ? (
                  <Trans>Off</Trans>
                ) : (
                  <Plural value={on} one="From # tracker" other="From # trackers" />
                )}
              </ImportListsState>
            )
          }}
        </SettingsSummary>
      }
      panelProps={{ p: 0 }}
    >
      <ImportListsSection />
    </SettingsSection>
  )
}

function ImportListSettingsAdmin() {
  const { t } = useLingui()
  const query = useImportListSettings()
  const { data } = query
  const save = useSaveImportListSettings({ silent: true })
  const { mutateAsync } = useSaveImportListSettings({ atOnce: true })
  const enabled = useInstantSave({
    value: data?.enabled ?? true,
    save: (checked) => mutateAsync({ enabled: checked }),
  })
  const interval = t`Sync interval (minutes)`
  const fields = useWaitingFields<{ intervalMinutes: number }>(data, { intervalMinutes: 15 }, { intervalMinutes: interval })

  return (
    <SettingsSection
      id="import-lists"
      title={<Trans>Import lists</Trans>}
      icon={IconListDetails}
      summary={
        <SettingsSummary query={query}>
          {() => {
            const { enabled: on, intervalMinutes } = query.data!
            const state = !on
              ? t`Off`
              : intervalMinutes % 60 === 0
                ? plural(intervalMinutes / 60, { 1: 'On, every hour', other: 'On, every # hours' })
                : plural(intervalMinutes, { 1: 'On, every minute', other: 'On, every # minutes' })
            return <ImportListsState>{state}</ImportListsState>
          }}
        </SettingsSummary>
      }
      dirty={fields.unsaved.length > 0}
      unsaved={fields.unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        save.reset()
        fields.discard()
      }}
      onSave={() => {
        const sent = fields.changes
        save.mutate(sent, { onSuccess: () => fields.saved(sent) })
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Enable import lists for everyone`}
          cue={enabled.cue}
          disabled={!data}
          control={<Switch checked={enabled.value} onChange={(e) => enabled.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          label={interval}
          disabled={!data}
          control={
            <SettingsNumberInput
              min={15}
              max={1440}
              value={fields.values.intervalMinutes}
              onChange={(intervalMinutes) => fields.set({ intervalMinutes })}
            />
          }
        />
      </SettingsRows>
      <ImportListsSection />
    </SettingsSection>
  )
}


/**
 * Which Maki account Kavita's reading belongs to, shown inside the Kavita card. Instance-wide on purpose: Kavita is one server
 * reached with one API key, so everything it reports is a single person's reading and there is no way
 * to tell two Kavita users apart from here. Naming the owner is what keeps the adopt/merge/zero-delta
 * chain intact: the recurring pass, the read-status import, the per-chapter sync and the push-back
 * all act as the same user, so a chapter read in Maki and re-reported by Kavita counts once.
 */
function KavitaOwnerField({
  value,
  onChange,
}: {
  value: string | null | undefined
  onChange: (userId: string | null) => void
}) {
  const { t } = useLingui()
  const { me, singleUser } = useAuth()
  const { data: bound } = useKavitaUser()
  const { data: users } = useUsers()

  // With one account there is nobody else to attribute the reading to. Still shown when it points
  // at some other, now disabled, account, since that is a setting worth being able to clear.
  if (singleUser && (bound?.userId == null || bound.userId === me?.id)) return null

  const options = (users ?? [])
    .filter((u) => !u.disabled && !u.pendingSetup)
    .map((u) => ({ value: String(u.id), label: u.displayName || u.userName }))
  const gone =
    value === undefined && users != null && bound?.userId != null && !options.some((o) => o.value === String(bound.userId))

  return (
    <Select
      mt="md"
      maw={420}
      label={t`Attribute Kavita's reading to`}
      error={gone && t`The chosen account was deleted or disabled. Choose another one to exchange reading progress again.`}
      description={t`Only this account can import from Kavita or push reads back.`}
      placeholder={t`Lowest-numbered admin`}
      clearable
      data={options}
      value={value !== undefined ? value : bound?.userId != null ? String(bound.userId) : null}
      onChange={onChange}
    />
  )
}

