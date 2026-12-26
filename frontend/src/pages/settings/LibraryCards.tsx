import { useMemo, useRef, useState, type FormEvent } from 'react'
import { SettingsGroupTitle } from '../../components/settings/SettingsGroupTitle'
import { useLabel } from '../../i18n-context'
import { useDebouncedValue } from '@mantine/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { ActionIcon, Button, Checkbox, Group, SegmentedControl, Stack, Switch, Text, TextInput } from '@mantine/core'
import {
  IconClock,
  IconFileText,
  IconFolder,
  IconLanguage,
  IconPencil,
  IconPhotoSearch,
  IconRoute,
  IconTrash,
  IconUsers,
  IconWand,
} from '../../lib/icons'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { DrillChoices, useDrillPages } from '../../components/ui/DrillPanel'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { notifications } from '../../lib/toast'
import { SettingsSection } from './SettingsSection'
import { activeSeries } from '../../lib/series'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import { MonoValue } from '../../components/ui/MonoValue'
import { Note } from '../../components/ui/Note'
import { errorText } from '../../api/errorText'
import { RecommendationModelSwitch } from '../../components/RecommendationModelSwitch'
import { NamingFormatInput } from '../../components/NamingFormatInput'
import { CONTENT_RATINGS } from '../../components/ContentRatingCards'
import { useIncognitoOptions, type IncognitoMode } from '../../components/ui/incognito'
import {
  useAddRootFolder,
  useDeleteRootFolder,
  useLibrarySettings,
  useNameParsingSettings,
  useNamingPreview,
  useSaveLibrarySettings,
  useSaveNameParsingSettings,
  useDumpProgress,
  useMetadataSettings,
  useMonitoringSettings,
  useRecommendationIndex,
  useRefreshMetadataDump,
  useRootFolders,
  useSaveMonitoringSettings,
  useSetEmbeddingModel,
  useRenameManySeries,
  useSeries,
  CONTENT_RATING_LABELS,
  type FolderNamingMode,
  useCreditScanSettings,
  useSaveCreditScanSettings,
  useSaveWatermarkSettings,
  useWatermarkSettings,
} from '../../api/hooks'
import { SettingsRow, SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { SaveCue } from '../../components/settings/SaveCue'
import { SettingRow } from '../../components/settings/SettingRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { FolderBrowserModal } from '../../components/settings/FolderBrowserModal'
import { RootFolderPathModal } from '../../components/settings/RootFolderPathModal'
import { RootFolderMinFreeInput } from '../../components/settings/RootFolderMinFreeInput'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { useNewControlMark } from './newSettings'
import type { RootFolder } from '../../api/types'
import { SUPPORTED_LOCALES } from '../../i18n'
import { MONITOR_HELP, MONITOR_OPTIONS, MONITOR_SHORT } from '../../components/series/SeriesActionsMenu'
import { DumpProgressBar } from '../../components/MetadataDumpProgress'
import { formatBytes, formatDateTime, formatList, formatNumber } from '../../format'
import { useAuth } from '../../auth/AuthProvider'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { useRecycleBin, useSetRecycleBinRetention } from '../../api/recycleBin'
import { RecycleBinModal } from '../../components/settings/RecycleBinModal'
import { AutoTagRulesModal } from '../../components/settings/AutoTagRulesModal'
import { useAutoTagRules } from '../../api/autoTagRules'
import { RootFolderRulesModal } from '../../components/settings/RootFolderRulesModal'
import { CreditGroupsModal } from '../../components/settings/CreditGroupsModal'
import { useRootFolderRules } from '../../api/rootFolderRules'
import { Tooltip } from '../../components/ui/Tooltip'
import { ProgressBar } from '../../components/ui/ProgressBar'

export function RootFoldersSection() {
  const { t } = useLingui()
  const [newPath, setNewPath] = useState('')
  const [browsing, setBrowsing] = useState(false)
  const { data: rootFolders } = useRootFolders()
  const addFolder = useAddRootFolder()
  const deleteFolder = useDeleteRootFolder()
  const [deleting, setDeleting] = useState<{ id: number; path: string } | null>(null)
  const [editing, setEditing] = useState<RootFolder | null>(null)
  const lowDiskMark = useNewControlMark('low-disk-hold')

  const add = () => {
    if (!newPath.trim()) return
    addFolder.mutate(newPath.trim(), {
      onSuccess: () => setNewPath(''),
    })
  }

  return (
    <SettingsSection
      id="root-folders"
      title={<Trans>Root folders</Trans>}
      panelProps={{ p: 0 }}
    >
      {rootFolders && rootFolders.length > 0 && (
        <div {...lowDiskMark}>
          <SettingsRows>
            {rootFolders.map((f) => (
              <SettingsRow
                key={f.id}
                title={<MonoValue value={f.path} copy minWidth="10rem" />}
                status={f.accessible ? null : { tone: 'danger', label: t`Inaccessible` }}
                summary={f.accessible ? <Trans>{formatBytes(f.freeSpace)} free</Trans> : null}
                aside={
                  <Group gap="xs" wrap="nowrap">
                    <NewSettingPill id="low-disk-hold" />
                    <Tooltip
                      label={t`Downloads into the folder wait while its drive has less free space than this, and carry on by themselves once there is room. 0 never waits.`}
                      maw={280}
                    >
                      <span>
                        <RootFolderMinFreeInput folder={f} />
                      </span>
                    </Tooltip>
                    <ActionIcon
                      variant="subtle"
                      onClick={() => setEditing(f)}
                      aria-label={t`Edit root folder`}
                    >
                      <IconPencil size={16} />
                    </ActionIcon>
                  </Group>
                }
              />
            ))}
          </SettingsRows>
        </div>
      )}
      {/* With no root folder yet, the New tab shows where to add one. */}
      <div {...(rootFolders && rootFolders.length > 0 ? {} : lowDiskMark)}>
        <SettingsRowsBlock>
          {rootFolders && rootFolders.length === 0 && (
            <SettingsHelp mb="xs">
              <Trans>New series need a root folder to go in.</Trans>
            </SettingsHelp>
          )}
          <Group
            component="form"
            align="flex-end"
            onSubmit={(e: FormEvent) => {
              e.preventDefault()
              add()
            }}
          >
            <TextInput
              label={t`Path`}
              placeholder={t`C:\\Manga or /library`}
              value={newPath}
              onChange={(e) => {
                setNewPath(e.currentTarget.value)
                if (addFolder.isError) addFolder.reset()
              }}
              style={{ flex: '1 1 16rem' }}
            />
            <Button variant="default" onClick={() => setBrowsing(true)}>
              <Trans>Browse</Trans>
            </Button>
            <Button type="submit" loading={addFolder.isPending}>
              <Trans>Add</Trans>
            </Button>
          </Group>
          {addFolder.error && (
            <Note tone="danger" role="alert" mt>
              {errorText(addFolder.error)}
            </Note>
          )}
        </SettingsRowsBlock>
      </div>

      <FolderBrowserModal
        opened={browsing}
        onClose={() => setBrowsing(false)}
        onSelect={(path) => {
          setNewPath(path)
          if (addFolder.isError) addFolder.reset()
        }}
        initialPath={newPath}
      />

      <RootFolderPathModal
        folder={editing}
        onClose={() => setEditing(null)}
        onRemove={(folder) => {
          setEditing(null)
          setDeleting({ id: folder.id, path: folder.path })
        }}
      />

      <ConfirmDialog
        opened={deleting !== null}
        onClose={() => setDeleting(null)}
        title={<Trans>Remove this root folder?</Trans>}
        context={deleting && <MonoValue value={deleting.path} copy wrap />}
        confirmLabel={<Trans>Remove folder</Trans>}
        loading={deleteFolder.isPending}
        onConfirm={() =>
          deleting &&
          deleteFolder.mutate(deleting.id, {
            onSuccess: () => setDeleting(null),
          })
        }
        items={[
          {
            effect: 'goes',
            label: <Trans>Every user's access to this folder</Trans>,
            note: <Trans>Adding it back starts with no grants.</Trans>,
          },
          { effect: 'stays', label: <Trans>Files on disk</Trans> },
        ]}
      />
    </SettingsSection>
  )
}

export function MetadataSection() {
  const { data: settings } = useMetadataSettings()
  const { data: progress } = useDumpProgress()
  const refresh = useRefreshMetadataDump()
  // "checking" is the six-hourly checksum request; showing a bar for it would flash a download
  // that isn't happening. The toast applies the same rule, see MetadataDumpProgress.
  const downloading = Boolean(progress?.running && progress.phase !== 'checking')
  const lastError = progress?.lastError
  const snapshotSize = settings ? formatBytes(settings.dumpSizeBytes) : undefined
  const refreshedAtLabel = settings?.dumpRefreshedAt
    ? formatDateTime(settings.dumpRefreshedAt)
    : undefined

  return (
    <SettingsSection
      id="metadata"
      title={<Trans>Metadata database</Trans>}
    >
      <Stack gap="sm">
        {downloading && progress && <DumpProgressBar progress={progress} />}
        {!downloading && lastError && (
          <Text size="sm" c="var(--danger)">
            <Trans>Last download failed: {lastError}. The next scheduled run retries.</Trans>
          </Text>
        )}
        <Group justify="space-between">
          <Text size="sm" c="var(--ink-3)">
            {settings === undefined ? (
              '...'
            ) : settings.dumpPresent ? (
              refreshedAtLabel ? (
                <Trans>
                  Snapshot on disk: {snapshotSize}, refreshed {refreshedAtLabel}
                </Trans>
              ) : (
                <Trans>Snapshot on disk: {snapshotSize}, refreshed at an unknown time</Trans>
              )
            ) : downloading ? (
              <Trans>First download in progress</Trans>
            ) : (
              <Trans>No snapshot downloaded yet</Trans>
            )}
          </Text>
          <Button
            variant="default"
            size="xs"
            loading={refresh.isPending}
            disabled={downloading}
            onClick={() =>
              refresh.mutate(undefined, {
                onSuccess: (result) =>
                  notifications.show({
                    message: result.alreadyRunning
                      ? now`A refresh is already running`
                      : now`Refresh started, downloading in the background if a new snapshot is available`,
                    color: result.alreadyRunning ? 'var(--neutral)' : 'var(--ok)',
                  }),
              })
            }
          >
            <Trans>Refresh now</Trans>
          </Button>
        </Group>
      </Stack>
    </SettingsSection>
  )
}

export function RecommendationIndexSection() {
  const { t } = useLingui()
  const { data: status } = useRecommendationIndex()
  const setModel = useSetEmbeddingModel()

  const selectModel = (kind: string) =>
    setModel.mutate(kind, {
      onSuccess: (r) =>
        notifications.show({
          message: r.switching
            ? kind === 'off'
              ? now`Turning embeddings off…`
              : now`Switching to ${kind}: downloading the model and index…`
            : r.reason,
          color: r.switching ? 'var(--info)' : 'var(--neutral)',
        }),
    })

  return (
    <SettingsSection
      id="recommendations"
      title={<Trans>Semantic search &amp; recommendations</Trans>}
      panelProps={{ p: 0 }}
    >
      <RecommendationModelSwitch
        row
        status={status}
        busy={setModel.isPending}
        onSelect={selectModel}
        description={t`Uses about 150 MB of RAM. Needs the local MangaBaka database above.`}
      />
    </SettingsSection>
  )
}

/** What a series starts with when it is added or imported: the specials rule and the incognito rules. */
export function NewSeriesDefaultsSection() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { data: monitoring } = useMonitoringSettings()
  const { mutateAsync } = useSaveMonitoringSettings({ silent: true })
  const mode = useInstantSave({
    value: monitoring?.defaultMode ?? 'All',
    save: (defaultMode) => mutateAsync({ defaultMode }),
  })
  const specials = useInstantSave({
    value: monitoring?.unmonitorSpecials ?? false,
    save: (unmonitorSpecials) => mutateAsync({ unmonitorSpecials }),
  })
  const chapterZero = useInstantSave({
    value: monitoring?.skipChapterZero ?? false,
    save: (skipChapterZero) => mutateAsync({ skipChapterZero }),
  })

  return (
    <SettingsSection
      id="monitoring"
      title={<Trans>New series defaults</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Monitoring`}
          hint={renderLabel(MONITOR_HELP[mode.value])}
          cue={mode.cue}
          disabled={!monitoring}
          control={
            <SegmentedControl
              data={MONITOR_OPTIONS.filter((o) => o.value !== 'None').map((o) => ({
                value: o.value,
                label: renderLabel(MONITOR_SHORT[o.value]),
              }))}
              value={mode.value}
              onChange={mode.change}
            />
          }
        />
        <SettingRow
          label={t`Skip specials`}
          hint={t`Decimal chapters like 10.5 stay listed but are never downloaded.`}
          cue={specials.cue}
          disabled={!monitoring}
          control={<Switch checked={specials.value} onChange={(e) => specials.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          settingId="skip-chapter-zero"
          label={t`Skip chapter 0`}
          hint={t`Chapter 0 stays listed but is not downloaded, under every monitoring mode.`}
          cue={chapterZero.cue}
          disabled={!monitoring}
          control={<Switch checked={chapterZero.value} onChange={(e) => chapterZero.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
      <SettingsRowsBlock>
        <SettingsGroupTitle mb={4}>
          <Trans>Incognito by content rating</Trans>
        </SettingsGroupTitle>
        <SettingsHelp>
          <Trans>"No scrobble" keeps a series off your trackers. "Full" also keeps it out of stats and history.</Trans>
        </SettingsHelp>
      </SettingsRowsBlock>
      <SettingsRows>
        {CONTENT_RATINGS.map((rating) => (
          <IncognitoRow key={rating} rating={rating} />
        ))}
      </SettingsRows>
    </SettingsSection>
  )
}

function IncognitoRow({ rating }: { rating: (typeof CONTENT_RATINGS)[number] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const options = useIncognitoOptions()
  const { data: settings } = useLibrarySettings()
  const { mutateAsync } = useSaveLibrarySettings({ silent: true })
  const mode = useInstantSave<IncognitoMode>({
    value: settings?.incognitoByRating?.[rating] ?? 'Off',
    save: (next) => mutateAsync({ incognitoByRating: { [rating]: next } }),
  })
  const ratingLabel = renderLabel(CONTENT_RATING_LABELS[rating])
  return (
    <SettingRow
      label={ratingLabel}
      cue={mode.cue}
      disabled={!settings}
      control={({ id, disabled }) => (
        <SegmentedControl
          id={id}
          aria-label={t`Incognito for ${ratingLabel}`}
          data={options}
          value={mode.value}
          disabled={disabled}
          onChange={(next) => mode.change(next as IncognitoMode)}
        />
      )}
    />
  )
}

/** What Maki writes into and next to the files: ComicInfo.xml and the folder poster. */
export function LibraryFilesSection() {
  const { t } = useLingui()
  const { data: settings } = useLibrarySettings()
  const { mutateAsync } = useSaveLibrarySettings({ silent: true })
  const comicInfo = useInstantSave({
    value: settings?.writeComicInfo ?? true,
    save: (writeComicInfo) => mutateAsync({ writeComicInfo }),
  })
  const cover = useInstantSave({
    value: settings?.writeCoverToFolder ?? false,
    save: (writeCoverToFolder) => mutateAsync({ writeCoverToFolder }),
  })

  return (
    <SettingsSection
      id="library-files"
      title={<Trans>ComicInfo &amp; covers</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Write ComicInfo.xml into imported files`}
          cue={comicInfo.cue}
          disabled={!settings}
          control={<Switch checked={comicInfo.value} onChange={(e) => comicInfo.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          label={t`Save a cover.jpg into each series' library folder`}
          cue={cover.cue}
          disabled={!settings}
          control={<Switch checked={cover.value} onChange={(e) => cover.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/** The background credit page scan: an admin's on or off for the whole instance. */
export function CreditScanSection() {
  const { t } = useLingui()
  const { data } = useCreditScanSettings()
  const { mutateAsync } = useSaveCreditScanSettings()
  const scan = useInstantSave({ value: data?.enabled ?? false, save: (enabled) => mutateAsync({ enabled }) })
  const [groupsOpen, setGroupsOpen] = useState(false)

  return (
    <SettingsSection
      id="credit-scan"
      title={<Trans>Credit pages</Trans>}
      description={
        <Trans>
          Finds credit pages ahead of time so chapters open with them already hidden for readers who turned on Hide
          credit pages. Never delays a download or import, and pauses while anyone reads.
        </Trans>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconPhotoSearch}
          label={t`Find credit pages in the background`}
          hint={t`Off, credit pages are still found when a chapter is opened, which can take a few seconds.`}
          cue={scan.cue}
          disabled={data == null}
          control={<Switch checked={scan.value} onChange={(e) => scan.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          icon={IconUsers}
          label={t`Release groups`}
          hint={t`Correct what Maki read off credit pages and ads.`}
          value={<Trans>Review groups</Trans>}
          onOpen={() => setGroupsOpen(true)}
        />
      </SettingsRows>
      <CreditGroupsModal opened={groupsOpen} onClose={() => setGroupsOpen(false)} />
    </SettingsSection>
  )
}

/** Aggregator watermark removal: an admin's on or off for the whole instance. */
export function WatermarkSection() {
  const { t } = useLingui()
  const { data } = useWatermarkSettings()
  const { mutateAsync } = useSaveWatermarkSettings()
  const remove = useInstantSave({ value: data?.enabled ?? false, save: (enabled) => mutateAsync({ enabled }) })
  const files = data?.files ?? 0
  const series = data?.series ?? 0
  const fileCount = formatNumber(files)
  const seriesCount = formatNumber(series)
  const searched = data?.searched ?? 0
  const total = data?.total ?? 0
  const searchedCount = formatNumber(searched)
  const left = Math.max(0, total - searched)
  const working = data?.working ?? null
  const workingSeries = working?.series
  const file = formatNumber(working?.file ?? 0)
  const fileTotal = formatNumber(working?.files ?? 0)
  const moving = working != null && !working.holding

  return (
    <SettingsSection
      id="watermarks"
      title={<Trans>Watermarks</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Remove aggregator watermarks`}
          hint={t`Learns the logo a site stamps on a series' pages and takes it out as pages are served and before they are upscaled. Files on disk stay as they are.`}
          cue={remove.cue}
          disabled={data == null}
          control={<Switch checked={remove.value} onChange={(e) => remove.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
      {data?.enabled && (
        <SettingsRowsBlock>
          {total > 0 && (
            <>
              <Text size="sm" className="tnum" mb={6}>
                {plural(total, {
                  one: `${searchedCount} of # chapter file searched`,
                  other: `${searchedCount} of # chapter files searched`,
                })}
              </Text>
              <ProgressBar kind={moving ? 'working' : 'share'} value={searched} max={total} />
              <Text size="sm" c="var(--ink-3)" mt="xs">
                {working == null ? (
                  left === 0 ? (
                    <Trans>Every chapter file has been searched. New files are searched as they arrive.</Trans>
                  ) : data.idle ? (
                    <Plural
                      value={left}
                      one="# chapter file could not be searched yet and is tried again later."
                      other="# chapter files could not be searched yet and are tried again later."
                    />
                  ) : (
                    <Trans>Waiting to start the next series.</Trans>
                  )
                ) : working.holding ? (
                  <Trans>Waiting while pages are read or enhanced: {workingSeries}</Trans>
                ) : working.phase === 'learning' ? (
                  <Trans>Learning the stamp of {workingSeries}</Trans>
                ) : working.files > 0 ? (
                  <Trans>
                    File {file} of {fileTotal} in {workingSeries}
                  </Trans>
                ) : (
                  <Trans>Searching {workingSeries}</Trans>
                )}
              </Text>
            </>
          )}
          <Text size="sm" c="var(--ink-3)" mt={total > 0 ? 4 : 0}>
            {files > 0 ? (
              <Trans>
                Found in {fileCount} <Plural value={files} one="chapter file" other="chapter files" /> of {seriesCount}{' '}
                <Plural value={series} one="series" other="series" /> so far.
              </Trans>
            ) : (
              <Trans>No watermark found yet.</Trans>
            )}
          </Text>
        </SettingsRowsBlock>
      )}
    </SettingsSection>
  )
}

type NamingPage = 'main' | 'folders'
const NAMING_PARENTS: Record<NamingPage, NamingPage> = { main: 'main', folders: 'main' }

export function NamingSection() {
  const { t } = useLingui()
  const { data: settings } = useLibrarySettings()
  const save = useSaveLibrarySettings({ silent: true, optimistic: false })
  const { mutateAsync } = useSaveLibrarySettings({ silent: true })
  const { data: everySeries } = useSeries()
  const allSeries = useMemo(() => activeSeries(everySeries ?? []), [everySeries])
  const seriesCount = allSeries.length
  const renameMany = useRenameManySeries()
  const [confirmRenameAll, setConfirmRenameAll] = useState(false)
  const namingPages = useDrillPages<NamingPage>('main', NAMING_PARENTS)
  const folderMode = useInstantSave<FolderNamingMode>({
    value: settings?.folderNamingMode ?? 'rename',
    save: (folderNamingMode) => mutateAsync({ folderNamingMode }),
  })
  const renameImported = useInstantSave({
    value: settings?.renameImportedFiles ?? true,
    save: (renameImportedFiles) => mutateAsync({ renameImportedFiles }),
  })
  const folderModes = [
    { value: 'rename', label: t`Rename the folder`, hint: t`It takes the series folder format.` },
    {
      value: 'keep-new-standard',
      label: t`Keep the name, new downloads elsewhere`,
      hint: t`New downloads go in a folder named by the format.`,
    },
    { value: 'keep-original', label: t`Keep the name for everything`, hint: t`New downloads go in the original folder too.` },
  ]

  // Null means "not edited yet, show what's stored".
  const [folderDraft, setFolderDraft] = useState<string | null>(null)
  const [chapterDraft, setChapterDraft] = useState<string | null>(null)
  const [chapterTitleDraft, setChapterTitleDraft] = useState<string | null>(null)
  const folderFormat = folderDraft ?? settings?.seriesFolderFormat ?? ''
  const chapterFormat = chapterDraft ?? settings?.chapterFormat ?? ''
  const chapterTitleFormat = chapterTitleDraft ?? settings?.chapterTitleFormat ?? ''
  const chapterTitleMark = useNewControlMark('chapter-title-format')

  const [debouncedFolder] = useDebouncedValue(folderFormat, 350)
  const [debouncedChapter] = useDebouncedValue(chapterFormat, 350)
  const [debouncedChapterTitle] = useDebouncedValue(chapterTitleFormat, 350)
  const preview = useNamingPreview(debouncedFolder, debouncedChapter, debouncedChapterTitle)
  const folderError = preview.data?.seriesFolderErrors.join('; ') || undefined
  const chapterError = preview.data?.chapterErrors.join('; ') || undefined
  const chapterTitleError = preview.data?.chapterTitleErrors?.join('; ') || undefined
  const stale =
    debouncedFolder !== folderFormat ||
    debouncedChapter !== chapterFormat ||
    debouncedChapterTitle !== chapterTitleFormat

  const unsaved = settings
    ? [
        folderFormat !== (settings.seriesFolderFormat ?? '') && t`Series folder format`,
        chapterFormat !== (settings.chapterFormat ?? '') && t`Chapter file format`,
        chapterTitleFormat.trim() !== (settings.chapterTitleFormat ?? '') && t`Chapter title format`,
      ].filter((name) => name !== false)
    : []
  const discard = () => {
    setFolderDraft(null)
    setChapterDraft(null)
    setChapterTitleDraft(null)
  }

  const chapterTitleExample =
    chapterTitleFormat.trim().length > 0 ? preview.data?.chapterTitleTitled || undefined : undefined
  const chapterTitleExamples = [
    { label: t`Untitled`, value: preview.data?.chapterTitleUntitled ?? '' },
    { label: t`One-shot`, value: preview.data?.chapterTitleOneShot ?? '' },
  ].filter((e) => e.value.length > 0)

  return (
    <SettingsSection
      id="naming"
      title={<Trans>Naming</Trans>}
      description={<Trans>Files already on disk keep their names until you rename them.</Trans>}
      dirty={unsaved.length > 0}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      // The server checks the formats too, so an outdated preview does not hold Save back.
      saveDisabled={!stale && Boolean(folderError || chapterError || chapterTitleError)}
      onSave={() =>
        save.mutate(
          {
            ...(folderDraft !== null && { seriesFolderFormat: folderDraft }),
            ...(chapterDraft !== null && { chapterFormat: chapterDraft }),
            ...(chapterTitleDraft !== null && { chapterTitleFormat: chapterTitleDraft.trim() }),
          },
          {
            // A format typed on while this one was being saved keeps waiting.
            onSuccess: () => {
              setFolderDraft((now) => (now === folderDraft ? null : now))
              setChapterDraft((now) => (now === chapterDraft ? null : now))
              setChapterTitleDraft((now) => (now === chapterTitleDraft ? null : now))
            },
          },
        )
      }
      onDiscard={() => {
        discard()
        save.reset()
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsBlock>
        <Stack gap="md" mb="md">
          <NamingFormatInput
            label={t`Series folder format`}
            value={folderFormat}
            example={preview.data?.seriesFolder}
            examplePending={preview.isLoading}
            error={folderError}
            onChange={setFolderDraft}
          />
          <NamingFormatInput
            label={t`Chapter file format`}
            value={chapterFormat}
            example={preview.data?.chapterFile}
            examplePending={preview.isLoading}
            error={chapterError}
            onChange={setChapterDraft}
          />
          <div id="setting-chapter-title-format" {...chapterTitleMark}>
            <NamingFormatInput
              label={t`Chapter title format`}
              labelExtra={<NewSettingPill id="chapter-title-format" />}
              description={t`Used by Komga and OPDS clients and written to ComicInfo.xml. Leave blank for Automatic.`}
              placeholder={t`Automatic`}
              mode="display"
              value={chapterTitleFormat}
              example={chapterTitleExample}
              examples={chapterTitleExamples}
              error={chapterTitleError}
              onChange={setChapterTitleDraft}
            />
          </div>
        </Stack>

        <Button
          variant="default"
          size="xs"
          // It renames to the stored formats, not to the ones still being typed.
          disabled={!allSeries.length || unsaved.length > 0}
          onClick={() => setConfirmRenameAll(true)}
        >
          <Trans>Rename every series to current format</Trans>
        </Button>
      </SettingsRowsBlock>

      <ConfirmDialog
        opened={confirmRenameAll}
        onClose={() => setConfirmRenameAll(false)}
        title={t`Rename every series`}
        description={
          <Trans>
            Renames the folders and files of all{' '}
            <Plural value={seriesCount} one="# series" other="# series" /> on disk to match the formats
            above. This can take a while.
          </Trans>
        }
        confirmLabel={<Trans>Rename all</Trans>}
        loading={renameMany.isPending}
        onConfirm={() =>
          renameMany.mutate(allSeries.map((s) => s.id), {
            onSuccess: (results) => {
              const renamed = results.filter((r) => r.applied).length
              const failed = results.filter((r) => r.error).length
              const failedCount = formatNumber(failed)
              notifications.show({
                // A plural even though "series" does not inflect in English: the count still
                // drives the verb in Polish and Russian, and only an ICU plural gives them the
                // categories to do it.
                message:
                  failed > 0
                    ? plural(renamed, {
                        one: `Renamed # series, ${failedCount} failed`,
                        other: `Renamed # series, ${failedCount} failed`,
                      })
                    : plural(renamed, { one: 'Renamed # series', other: 'Renamed # series' }),
                color: failed > 0 ? 'var(--warn)' : 'var(--ok)',
              })
              setConfirmRenameAll(false)
            },
          })
        }
      />

      <SettingsRowsDrill page={namingPages.page} depth={namingPages.depth}>
        {namingPages.page === 'main' && (
          <SettingsRows>
            <SettingRow
              ref={namingPages.rowRef('folders')}
              icon={IconFolder}
              label={<Trans>Folders on import</Trans>}
              value={folderModes.find((m) => m.value === folderMode.value)?.label}
              cue={folderMode.cue}
              disabled={!settings}
              onOpen={() => namingPages.open('folders')}
            />
          </SettingsRows>
        )}
        {namingPages.page === 'folders' && (
          <SettingsRowsDrillPage
            title={<Trans>Folders on import</Trans>}
            backRef={namingPages.backRef}
            onBack={namingPages.back}
            cue={folderMode.cue}
          >
            <SettingsRowsBlock>
              <div className="settings-drill-choices">
                <DrillChoices
                  label={t`Folders on import`}
                  value={folderMode.value}
                  options={folderModes}
                  onPick={(value) => folderMode.change(value as FolderNamingMode)}
                />
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>

      <SettingsRows>
        <SettingRow
          icon={IconFileText}
          label={t`Rename imported files to the chapter file format`}
          cue={renameImported.cue}
          disabled={!settings}
          control={<Switch checked={renameImported.value} onChange={(e) => renameImported.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/** Which languages' volume and chapter words the release and file name parsers read besides English. */
export function NameParsingSection() {
  const { t } = useLingui()
  const { data: settings } = useNameParsingSettings()
  const { mutateAsync } = useSaveNameParsingSettings()
  const chosen = useInstantSave<string[]>({ value: settings?.languages ?? [], save: (languages) => mutateAsync(languages) })
  const doneRef = useRef<HTMLButtonElement>(null)
  const [choosing, setChoosing] = useState(false)
  const nameOf = (code: string) => SUPPORTED_LOCALES.find((l) => l.code === code)?.label ?? code
  const enabled = (settings?.available ?? []).filter((l) => chosen.value.includes(l.code))

  return (
    <SettingsSection
      id="name-parsing"
      title={<Trans>File name parsing</Trans>}
      description={<Trans>English markers like v01 and Ch. 12 are always read. Turn on a language to read its markers too.</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconLanguage}
          label={<Trans>Also read</Trans>}
          value={enabled.length > 0 ? formatList(enabled.map((l) => nameOf(l.code))) : <Trans>No other languages</Trans>}
          cue={chosen.cue}
          disabled={!settings}
          onOpen={() => setChoosing(true)}
        />
      </SettingsRows>
      <Modal
        opened={choosing}
        onClose={() => setChoosing(false)}
        size={MODAL_SIZE.wide}
        title={<ModalHeading title={t`File name parsing`} />}
      >
        <div className="marker-table" role="group" aria-label={t`Languages to read markers in`}>
          <div className="marker-table-head" aria-hidden>
            <span>
              <Trans>Language</Trans>
            </span>
            <span>
              <Trans>Volume markers</Trans>
            </span>
            <span>
              <Trans>Chapter markers</Trans>
            </span>
          </div>
          {settings?.available.map((language) => {
            const on = chosen.value.includes(language.code)
            const volumes = language.volumeWords.join(', ')
            const chapters = language.chapterWords.join(', ')
            return (
              <div key={language.code} className="marker-table-row">
                <span>
                  <Checkbox
                    label={nameOf(language.code)}
                    checked={on}
                    onChange={(e) =>
                      chosen.change(
                        e.currentTarget.checked
                          ? [...chosen.value, language.code]
                          : chosen.value.filter((c) => c !== language.code),
                      )
                    }
                  />
                </span>
                <Text size="sm" c={volumes ? 'var(--ink-2)' : 'var(--ink-3)'} className="marker-table-cell">
                  <span className="marker-table-label">
                    <Trans>Volumes</Trans>
                  </span>
                  {volumes || <Trans>None</Trans>}
                </Text>
                <Text size="sm" c={chapters ? 'var(--ink-2)' : 'var(--ink-3)'} className="marker-table-cell">
                  <span className="marker-table-label">
                    <Trans>Chapters</Trans>
                  </span>
                  {chapters || <Trans>None</Trans>}
                </Text>
              </div>
            )
          })}
        </div>
        <ModalFooter status={<SaveCue cue={chosen.cue} onActed={() => doneRef.current?.focus()} />}>
          <Button ref={doneRef} onClick={() => setChoosing(false)}>
            <Trans>Done</Trans>
          </Button>
        </ModalFooter>
      </Modal>
    </SettingsSection>
  )
}

/**
 * How long deleted files wait, and the way into the bin itself. The list opens in a modal: one
 * removed series can put hundreds of files in it, too many for a settings card.
 */
export function RecycleBinSection() {
  const { t } = useLingui()
  const { me } = useAuth()
  const isAdmin = me?.isAdmin ?? false
  const { data: bin } = useRecycleBin()
  const setRetention = useSetRecycleBinRetention()
  const [retention, setRetentionDraft] = useState<number | null>(null)
  const [browsing, setBrowsing] = useState(false)

  const count = bin?.entries.length ?? 0
  const days = bin?.retentionDays ?? 14
  const totalSize = formatBytes(bin?.totalBytes)
  const dirty = retention !== null && retention !== days

  return (
    <SettingsSection
      id="recycle-bin"
      title={<Trans>Recycle bin</Trans>}
      dirty={dirty}
      unsaved={dirty ? [t`Keep deleted files (days)`] : []}
      saving={setRetention.isPending}
      saveError={setRetention.error}
      savedAt={setRetention.isSuccess ? setRetention.submittedAt : 0}
      onSave={() => {
        if (retention !== null) setRetention.mutate(retention, { onSuccess: () => setRetentionDraft(null) })
      }}
      onDiscard={() => {
        setRetentionDraft(null)
        setRetention.reset()
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconTrash}
          label={<Trans>Deleted files</Trans>}
          value={
            count === 0 ? (
              <Trans>The recycle bin is empty.</Trans>
            ) : (
              <Plural value={count} one={`# file, ${totalSize}`} other={`# files, ${totalSize}`} />
            )
          }
          onOpen={() => setBrowsing(true)}
        />
        {isAdmin && (
          <SettingRow
            icon={IconClock}
            label={t`Keep deleted files (days)`}
            hint={t`0 deletes them for good on the next housekeeping pass.`}
            control={<SettingsNumberInput min={0} max={365} value={retention ?? days} onChange={setRetentionDraft} />}
          />
        )}
      </SettingsRows>
      <RecycleBinModal opened={browsing} onClose={() => setBrowsing(false)} />
    </SettingsSection>
  )
}

/** Auto-tag rules live in a modal: a list of rules is too long for a card, and editing one drills down. */
export function AutoTagRulesSection() {
  const { data: rules } = useAutoTagRules()
  const [open, setOpen] = useState(false)
  const count = rules?.length ?? 0
  const active = rules?.filter((r) => r.enabled).length ?? 0

  return (
    <SettingsSection
      id="auto-tag-rules"
      title={<Trans>Auto-tag rules</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconWand}
          label={<Trans>Rules</Trans>}
          value={
            count === 0 ? (
              <Trans>No rules yet.</Trans>
            ) : (
              <Plural value={count} one={`# rule, ${active} on`} other={`# rules, ${active} on`} />
            )
          }
          onOpen={() => setOpen(true)}
        />
      </SettingsRows>
      <AutoTagRulesModal opened={open} onClose={() => setOpen(false)} />
    </SettingsSection>
  )
}

/** Root folder rules live in a modal of their own, beside the folder table rather than inside it. */
export function RootFolderRulesSection() {
  const { data: rules } = useRootFolderRules()
  const [open, setOpen] = useState(false)
  const count = rules?.length ?? 0
  const active = rules?.filter((r) => r.enabled).length ?? 0

  return (
    <SettingsSection
      id="root-folder-rules"
      title={<Trans>Root folder rules</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconRoute}
          label={<Trans>Rules</Trans>}
          value={
            count === 0 ? (
              <Trans>No rules yet. New series go to the first root folder.</Trans>
            ) : (
              <Plural value={count} one={`# rule, ${active} on`} other={`# rules, ${active} on`} />
            )
          }
          onOpen={() => setOpen(true)}
        />
      </SettingsRows>
      <RootFolderRulesModal opened={open} onClose={() => setOpen(false)} />
    </SettingsSection>
  )
}
