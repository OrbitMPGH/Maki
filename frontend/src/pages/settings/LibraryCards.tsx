import { useMemo, useState, type FormEvent } from 'react'
import { SettingsGroupTitle } from '../../components/settings/SettingsGroupTitle'
import { useQueryClient } from '@tanstack/react-query'
import { useLabel } from '../../i18n-context'
import { useDebouncedValue } from '@mantine/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import {
  ActionIcon,
  Box,
  Button,
  Checkbox,
  Group,
  Input,
  Modal,
  Progress,
  SegmentedControl,
  Stack,
  Switch,
  Text,
  TextInput,
  Tooltip,
} from '@mantine/core'
import { IconFolder, IconLanguage, IconPencil, IconRoute, IconTrash, IconUsers, IconWand } from '../../lib/icons'
import { SettingsDrill, SettingsDrillPage } from '../../components/settings/SettingsDrill'
import { DrillBack, DrillChoices, DrillRow, useDrillPages } from '../../components/ui/DrillPanel'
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
  type LibrarySettings,
  useCreditScanSettings,
  useSaveCreditScanSettings,
  useSaveWatermarkSettings,
  useWatermarkSettings,
} from '../../api/hooks'
import { SettingsRow, SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { SettingsSummaryRow } from '../../components/settings/SettingsSummaryRow'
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
                      withArrow
                      multiline
                      w={280}
                    >
                      <span>
                        <RootFolderMinFreeInput folder={f} />
                      </span>
                    </Tooltip>
                    <ActionIcon
                      variant="subtle"
                      onClick={() => setEditing(f)}
                      aria-label={t`Change root folder path`}
                    >
                      <IconPencil size={16} />
                    </ActionIcon>
                    <ActionIcon
                      variant="subtle"
                      color="var(--danger)"
                      onClick={() => setDeleting({ id: f.id, path: f.path })}
                      aria-label={t`Remove root folder`}
                    >
                      <IconTrash size={16} />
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

      <RootFolderPathModal folder={editing} onClose={() => setEditing(null)} />

      <ConfirmDialog
        opened={deleting !== null}
        onClose={() => setDeleting(null)}
        title={<Trans>Remove this root folder?</Trans>}
        confirmLabel={<Trans>Remove folder</Trans>}
        loading={deleteFolder.isPending}
        onConfirm={() =>
          deleting &&
          deleteFolder.mutate(deleting.id, {
            onSuccess: () => setDeleting(null),
          })
        }
      >
        <Stack gap="xs">
          {deleting && (
            <Text component="div" size="sm">
              <MonoValue value={deleting.path} copy wrap />
            </Text>
          )}
          <Text size="sm">
            <Trans>
              Files on disk are not touched. Every user's access to this folder is removed, and
              adding it back later starts with no grants.
            </Trans>
          </Text>
        </Stack>
      </ConfirmDialog>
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
    >
      <RecommendationModelSwitch
        status={status}
        busy={setModel.isPending}
        onSelect={selectModel}
        description={t`Uses about 150 MB of RAM. Needs the local MangaBaka database above.`}
      />
    </SettingsSection>
  )
}

/**
 * The library settings are one record with one PUT, and the three required fields have to travel
 * with every write. Same idea as useUiPatch: patch what changed, carry the rest over.
 */
function useLibraryPatch() {
  const { data: settings } = useLibrarySettings()
  const save = useSaveLibrarySettings()
  const queryClient = useQueryClient()
  const patch = (changes: Partial<LibrarySettings>) => {
    // Merge over the freshest cache, not `settings`: that's a render snapshot, and two patches
    // fired before the first refetch lands would otherwise have the second undo the first.
    const current = queryClient.getQueryData<LibrarySettings>(['settings', 'library']) ?? settings
    save.mutate(
      {
        writeComicInfo: current?.writeComicInfo ?? true,
        folderNamingMode: current?.folderNamingMode ?? 'rename',
        writeCoverToFolder: current?.writeCoverToFolder ?? false,
        ...changes,
      },
      { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
    )
  }
  return { settings, patch }
}

/** What a series starts with when it is added or imported: the specials rule and the incognito rules. */
export function NewSeriesDefaultsSection() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const incognitoOptions = useIncognitoOptions()
  const { data: monitoring } = useMonitoringSettings()
  const saveMonitoring = useSaveMonitoringSettings()
  const { settings, patch } = useLibraryPatch()
  const chapterZeroMark = useNewControlMark('skip-chapter-zero')

  return (
    <SettingsSection
      id="monitoring"
      title={<Trans>New series defaults</Trans>}
    >
      <Input.Wrapper label={t`Monitoring`} mb="md">
        <SegmentedControl
          mt={4}
          aria-label={t`Monitoring`}
          aria-describedby="monitoring-default-help"
          data={MONITOR_OPTIONS.filter((o) => o.value !== 'None').map((o) => ({
            value: o.value,
            label: renderLabel(MONITOR_SHORT[o.value]),
          }))}
          value={monitoring?.defaultMode ?? 'All'}
          onChange={(value) => saveMonitoring.mutate({ defaultMode: value })}
        />
        <SettingsHelp id="monitoring-default-help" mb={0}>{renderLabel(MONITOR_HELP[monitoring?.defaultMode ?? 'All'])}</SettingsHelp>
      </Input.Wrapper>
      <Switch
        mb="md"
        label={t`Skip specials`}
        description={t`Decimal chapters like 10.5 stay listed but are never downloaded.`}
        checked={monitoring?.unmonitorSpecials ?? false}
        onChange={(e) => saveMonitoring.mutate({ unmonitorSpecials: e.currentTarget.checked })}
      />
      <div id="setting-skip-chapter-zero" {...chapterZeroMark}>
        <Switch
          mb="lg"
          label={
            <>
              {t`Skip chapter 0`}
              <NewSettingPill id="skip-chapter-zero" />
            </>
          }
          description={t`Chapter 0 stays listed but is not downloaded, under every monitoring mode.`}
          checked={monitoring?.skipChapterZero ?? false}
          onChange={(e) => saveMonitoring.mutate({ skipChapterZero: e.currentTarget.checked })}
        />
      </div>

      <SettingsGroupTitle mb={4}>
        <Trans>Incognito by content rating</Trans>
      </SettingsGroupTitle>
      <SettingsHelp mb="sm">
        <Trans>"No scrobble" keeps a series off your trackers. "Full" also keeps it out of stats and history.</Trans>
      </SettingsHelp>
      <Stack gap="xs">
        {CONTENT_RATINGS.map((rating) => {
          const ratingLabel = renderLabel(CONTENT_RATING_LABELS[rating])
          return (
            <Group key={rating} gap="sm" wrap="nowrap">
              <Text size="sm" w={110} style={{ flexShrink: 0 }}>
                {ratingLabel}
              </Text>
              <SegmentedControl
                aria-label={t`Incognito for ${ratingLabel}`}
                size="xs"
                data={incognitoOptions}
                value={settings?.incognitoByRating?.[rating] ?? 'Off'}
                disabled={!settings}
                onChange={(value) =>
                  patch({
                    incognitoByRating: {
                      ...(settings?.incognitoByRating ?? {}),
                      [rating]: value as IncognitoMode,
                    },
                  })
                }
              />

            </Group>
          )
        })}
      </Stack>
    </SettingsSection>
  )
}

/** What Maki writes into and next to the files: ComicInfo.xml and the folder poster. */
export function LibraryFilesSection() {
  const { t } = useLingui()
  const { settings, patch } = useLibraryPatch()

  return (
    <SettingsSection
      id="library-files"
      title={<Trans>ComicInfo &amp; covers</Trans>}
    >
      <Switch
        mb="lg"
        label={t`Write ComicInfo.xml into imported files`}
        checked={settings?.writeComicInfo ?? true}
        onChange={(e) => patch({ writeComicInfo: e.currentTarget.checked })}
      />
      <Switch
        label={t`Save a cover.jpg into each series' library folder`}
        checked={settings?.writeCoverToFolder ?? false}
        onChange={(e) => patch({ writeCoverToFolder: e.currentTarget.checked })}
      />
    </SettingsSection>
  )
}

/** The background credit page scan: an admin's on or off for the whole instance. */
export function CreditScanSection() {
  const { t } = useLingui()
  const { data } = useCreditScanSettings()
  const save = useSaveCreditScanSettings()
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
      savedAt={save.isSuccess ? save.submittedAt : 0}
    >
      <Switch
        label={t`Find credit pages in the background`}
        description={t`Off, credit pages are still found when a chapter is opened, which can take a few seconds.`}
        checked={data?.enabled ?? false}
        disabled={data == null}
        onChange={(e) => save.mutate({ enabled: e.currentTarget.checked })}
      />
      <Box mt="lg">
        <SettingsSummaryRow
          label={<Trans>Release groups</Trans>}
          summary={
            <Trans>See the release groups behind the credit pages and ads Maki hides, and correct what it read off them.</Trans>
          }
          icon={IconUsers}
          action={<Trans>Review groups</Trans>}
          onClick={() => setGroupsOpen(true)}
        />
      </Box>
      <CreditGroupsModal opened={groupsOpen} onClose={() => setGroupsOpen(false)} />
    </SettingsSection>
  )
}

/** Aggregator watermark removal: an admin's on or off for the whole instance. */
export function WatermarkSection() {
  const { t } = useLingui()
  const { data } = useWatermarkSettings()
  const save = useSaveWatermarkSettings()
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
      savedAt={save.isSuccess ? save.submittedAt : 0}
    >
      <Switch
        label={t`Remove aggregator watermarks`}
        description={t`Learns the logo a site stamps on a series' pages and takes it out as pages are served and before they are upscaled. Files on disk stay as they are.`}
        checked={data?.enabled ?? false}
        disabled={data == null}
        onChange={(e) => save.mutate({ enabled: e.currentTarget.checked })}
      />
      {data?.enabled && (
        <Box mt="md">
          {total > 0 && (
            <>
              <Text size="sm" className="tnum" mb={6}>
                {plural(total, {
                  one: `${searchedCount} of # chapter file searched`,
                  other: `${searchedCount} of # chapter files searched`,
                })}
              </Text>
              <Progress
                value={(searched / total) * 100}
                size="sm"
                animated={moving}
                striped={moving}
                aria-label={t`Watermark search progress`}
              />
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
        </Box>
      )}
    </SettingsSection>
  )
}

type NamingPage = 'main' | 'folders'
const NAMING_PARENTS: Record<NamingPage, NamingPage> = { main: 'main', folders: 'main' }

export function NamingSection() {
  const { t } = useLingui()
  const { settings, patch } = useLibraryPatch()
  const { data: everySeries } = useSeries()
  const allSeries = useMemo(() => activeSeries(everySeries ?? []), [everySeries])
  const seriesCount = allSeries.length
  const renameMany = useRenameManySeries()
  const [confirmRenameAll, setConfirmRenameAll] = useState(false)
  const namingPages = useDrillPages<NamingPage>('main', NAMING_PARENTS)
  const folderMode = settings?.folderNamingMode ?? 'rename'
  const folderModes = [
    { value: 'rename', label: t`Rename the folder`, hint: t`It takes the series folder format.` },
    {
      value: 'keep-new-standard',
      label: t`Keep the name, new downloads elsewhere`,
      hint: t`New downloads go in a folder named by the format.`,
    },
    { value: 'keep-original', label: t`Keep the name for everything`, hint: t`New downloads go in the original folder too.` },
  ]

  // Null means "not edited yet, show what's stored". Keeping the two apart is what lets the field
  // stay editable while a save is in flight without the response yanking the caret back.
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

  const saveFormats = () => {
    // A stale preview doesn't block the save: the server validates too, and a commit that lands
    // inside the debounce window (closing the token picker right after inserting one) would
    // otherwise be dropped silently.
    if (!settings || (!stale && (folderError || chapterError || chapterTitleError))) {
      return
    }

    const storedTitleFormat = settings.chapterTitleFormat ?? ''
    if (
      folderFormat === settings.seriesFolderFormat &&
      chapterFormat === settings.chapterFormat &&
      chapterTitleFormat.trim() === storedTitleFormat
    ) {
      return
    }

    patch({
      seriesFolderFormat: folderFormat,
      chapterFormat: chapterFormat,
      chapterTitleFormat: chapterTitleFormat.trim(),
    })
  }

  const chapterTitleExamples =
    chapterTitleFormat.trim().length > 0 && preview.data?.chapterTitleTitled
      ? [
          { label: t`Titled`, value: preview.data.chapterTitleTitled },
          { label: t`Untitled`, value: preview.data.chapterTitleUntitled ?? '' },
          { label: t`One-shot`, value: preview.data.chapterTitleOneShot ?? '' },
        ].filter((e) => e.value.length > 0)
      : undefined

  return (
    <SettingsSection
      id="naming"
      title={<Trans>Naming</Trans>}
      description={<Trans>Files already on disk keep their names until you rename them.</Trans>}
    >
      <Stack gap="md" mb="md">
        <NamingFormatInput
          label={t`Series folder format`}
          value={folderFormat}
          example={preview.data?.seriesFolder}
          examplePending={preview.isLoading}
          error={folderError}
          onChange={setFolderDraft}
          onCommit={saveFormats}
        />
        <NamingFormatInput
          label={t`Chapter file format`}
          value={chapterFormat}
          example={preview.data?.chapterFile}
          examplePending={preview.isLoading}
          error={chapterError}
          onChange={setChapterDraft}
          onCommit={saveFormats}
        />
        <div id="setting-chapter-title-format" {...chapterTitleMark}>
          <NamingFormatInput
            label={t`Chapter title format`}
            labelExtra={<NewSettingPill id="chapter-title-format" />}
            description={t`Used by Komga and OPDS clients and written to ComicInfo.xml. Leave blank for Automatic.`}
            placeholder={t`Automatic`}
            mode="display"
            value={chapterTitleFormat}
            examples={chapterTitleExamples}
            error={chapterTitleError}
            onChange={setChapterTitleDraft}
            onCommit={saveFormats}
          />
        </div>
      </Stack>

      <Button
        variant="default"
        size="xs"
        mb="sm"
        disabled={!allSeries.length}
        onClick={() => setConfirmRenameAll(true)}
      >
        <Trans>Rename every series to current format</Trans>
      </Button>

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

      <SettingsDrill page={namingPages.page} depth={namingPages.depth}>
        {namingPages.page === 'main' && (
          <DrillRow
            ref={namingPages.rowRef('folders')}
            icon={IconFolder}
            label={<Trans>Folders on import</Trans>}
            value={folderModes.find((m) => m.value === folderMode)?.label}
            onClick={() => namingPages.open('folders')}
          />
        )}
        {namingPages.page === 'folders' && (
          <SettingsDrillPage>
            <DrillBack ref={namingPages.backRef} title={<Trans>Folders on import</Trans>} onBack={namingPages.back} />
            <div className="settings-drill-choices">
              <DrillChoices
                label={t`Folders on import`}
                value={folderMode}
                options={folderModes}
                onPick={(value) => patch({ folderNamingMode: value as FolderNamingMode })}
              />
            </div>
          </SettingsDrillPage>
        )}
      </SettingsDrill>

      <Switch
        mt="sm"
        label={t`Rename imported files to the chapter file format`}
        checked={settings?.renameImportedFiles ?? true}
        onChange={(e) => patch({ renameImportedFiles: e.currentTarget.checked })}
      />
    </SettingsSection>
  )
}

/** Which languages' volume and chapter words the release and file name parsers read besides English. */
export function NameParsingSection() {
  const { t } = useLingui()
  const { data: settings } = useNameParsingSettings()
  const save = useSaveNameParsingSettings()
  const [choosing, setChoosing] = useState(false)
  const nameOf = (code: string) => SUPPORTED_LOCALES.find((l) => l.code === code)?.label ?? code
  const enabled = (settings?.available ?? []).filter((l) => settings?.languages.includes(l.code))

  const apply = (languages: string[]) =>
    save.mutate(languages, {
      onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }),
    })

  return (
    <SettingsSection
      id="name-parsing"
      title={<Trans>File name parsing</Trans>}
      description={<Trans>English markers like v01 and Ch. 12 are always read. Turn on a language to read its markers too.</Trans>}
    >
      <SettingsSummaryRow
        label={<Trans>Also read</Trans>}
        summary={enabled.length > 0 ? formatList(enabled.map((l) => nameOf(l.code))) : <Trans>No other languages</Trans>}
        icon={IconLanguage}
        action={<Trans>Choose languages</Trans>}
        onClick={() => setChoosing(true)}
      />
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
            const on = (settings.languages ?? []).includes(language.code)
            const volumes = language.volumeWords.join(', ')
            const chapters = language.chapterWords.join(', ')
            return (
              <div key={language.code} className="marker-table-row">
                <span>
                  <Checkbox
                    label={nameOf(language.code)}
                    checked={on}
                    disabled={save.isPending}
                    onChange={(e) =>
                      apply(
                        e.currentTarget.checked
                          ? [...settings.languages, language.code]
                          : settings.languages.filter((c) => c !== language.code),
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
        <ModalFooter>
          <Button onClick={() => setChoosing(false)}>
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
      saving={setRetention.isPending}
      onSave={() => {
        if (retention === null) return
        setRetention.mutate(retention, {
          onSuccess: () => {
            setRetentionDraft(null)
            notifications.show({ message: now`Saved`, color: 'var(--ok)' })
          },
        })
      }}
      onDiscard={() => setRetentionDraft(null)}
    >
      <Stack>
        <SettingsSummaryRow
          label={<Trans>Deleted files</Trans>}
          summary={
            count === 0 ? (
              <Trans>The recycle bin is empty.</Trans>
            ) : (
              <Plural value={count} one={`# file, ${totalSize}`} other={`# files, ${totalSize}`} />
            )
          }
          icon={IconTrash}
          action={<Trans>Open recycle bin</Trans>}
          onClick={() => setBrowsing(true)}
        />
        {isAdmin && (
          <SettingsNumberInput
            label={t`Keep deleted files (days)`}
            description={t`0 deletes them for good on the next housekeeping pass.`}
            min={0}
            max={365}
            value={retention ?? days}
            onChange={setRetentionDraft}
          />
        )}
      </Stack>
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
    >
      <SettingsSummaryRow
        label={<Trans>Rules</Trans>}
        summary={
          count === 0 ? (
            <Trans>No rules yet.</Trans>
          ) : (
            <Plural value={count} one={`# rule, ${active} on`} other={`# rules, ${active} on`} />
          )
        }
        icon={IconWand}
        action={<Trans>Manage rules</Trans>}
        onClick={() => setOpen(true)}
      />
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
    >
      <SettingsSummaryRow
        label={<Trans>Rules</Trans>}
        summary={
          count === 0 ? (
            <Trans>No rules yet. New series go to the first root folder.</Trans>
          ) : (
            <Plural value={count} one={`# rule, ${active} on`} other={`# rules, ${active} on`} />
          )
        }
        icon={IconRoute}
        action={<Trans>Manage rules</Trans>}
        onClick={() => setOpen(true)}
      />
      <RootFolderRulesModal opened={open} onClose={() => setOpen(false)} />
    </SettingsSection>
  )
}
