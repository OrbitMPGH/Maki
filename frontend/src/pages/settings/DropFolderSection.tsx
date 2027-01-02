import { useState } from 'react'
import { Button, Group, Switch, Text, TextInput } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import {
  useDropFolderSettings,
  useDropFolderStatus,
  useRunDropFolder,
  useSaveDropFolderSettings,
  type DropFolderSettings,
} from '../../api/dropFolder'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { SettingsLoadError } from '../../components/settings/SettingsLoadError'
import { DrillChoices, useDrillPages } from '../../components/ui/DrillPanel'
import { FolderBrowserModal } from '../../components/settings/FolderBrowserModal'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { stillWaiting } from '../../components/settings/useWaitingFields'
import { formatDateTime } from '../../format'
import { IconClock, IconCopy, IconFolder, IconFolderDown, IconFolderSearch, IconRefresh } from '../../lib/icons'
import { SettingsSection } from './SettingsSection'
import { SettingsSummary } from './SettingsGroup'

type Page = 'main' | 'folder' | 'interval' | 'files'

const PARENTS: Record<Page, Page> = { main: 'main', folder: 'main', interval: 'main', files: 'main' }

/**
 * A folder Maki polls for comics. Whatever names exactly one library series is imported into it;
 * the rest waits in the Manual import tab. The rows show every setting's current value, and each
 * opens a page of its own. All of it waits for Save: it moves files, and needs its folder first.
 */
export function DropFolderSection() {
  const { t } = useLingui()
  const settingsQuery = useDropFolderSettings()
  const { data: saved } = settingsQuery
  const { data: status } = useDropFolderStatus()
  const save = useSaveDropFolderSettings()
  const run = useRunDropFolder()
  const pages = useDrillPages<Page>('main', PARENTS)
  const [draft, setDraft] = useState<Partial<DropFolderSettings>>({})
  const [browsing, setBrowsing] = useState(false)

  const stored: DropFolderSettings = saved ?? { enabled: false, path: null, intervalMinutes: 5, placement: 'copy' }
  const current = { ...stored, ...draft }
  const unsaved = [
    current.enabled !== stored.enabled && t`Import from a drop folder`,
    (current.path ?? '') !== (stored.path ?? '') && t`Folder`,
    current.intervalMinutes !== stored.intervalMinutes && t`Check every`,
    current.placement !== stored.placement && t`Files`,
  ].filter((name) => name !== false)
  const dirty = unsaved.length > 0
  const patch = (p: Partial<DropFolderSettings>) => setDraft((d) => ({ ...d, ...p }))
  const minutes = current.intervalMinutes
  const pendingCount = status?.pending.length ?? 0
  const placements = [
    {
      value: 'copy',
      label: t`Copy`,
      hint: t`Matched comics are hardlinked or copied, as the download settings say. The originals stay in the drop folder and are not imported again.`,
    },
    {
      value: 'move',
      label: t`Move`,
      hint: t`Matched comics move into the series folder. Archives that have to be converted are built there and their originals stay.`,
    },
  ]

  return (
    <SettingsSection
      id="drop-folder"
      title={<Trans>Drop folder</Trans>}
      icon={IconFolderDown}
      hint={t`Comics you put in it are imported by themselves.`}
      summary={
        <SettingsSummary query={settingsQuery}>
          {() =>
            !stored.enabled ? (
              <Trans>Off</Trans>
            ) : status?.lastError ? (
              <span className="settings-value" data-tone="danger">
                <Trans>Couldn't read the folder</Trans>
              </span>
            ) : stored.placement === 'move' ? (
              <Plural value={stored.intervalMinutes} _1="Every minute, moves" other="Every # minutes, moves" />
            ) : (
              <Plural value={stored.intervalMinutes} _1="Every minute, copies" other="Every # minutes, copies" />
            )
          }
        </SettingsSummary>
      }
      description={
        <Trans>
          Maki checks this folder for comics. Anything that names exactly one series in your library is imported into
          it; the rest waits in Manual import.
        </Trans>
      }
      dirty={dirty}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onSave={() => save.mutate(draft, { onSuccess: () => setDraft((d) => stillWaiting(d, draft)) })}
      onDiscard={() => {
        setDraft({})
        save.reset()
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsLoadError query={settingsQuery} />
      <SettingsRows>
        <SettingRow
          icon={IconFolderDown}
          label={t`Import from a drop folder`}
          disabled={!saved}
          control={<Switch checked={current.enabled} onChange={(e) => patch({ enabled: e.currentTarget.checked })} />}
        />
      </SettingsRows>
      <SettingsRowsDrill page={pages.page} depth={pages.depth}>
        {pages.page === 'main' && (
          <SettingsRows>
            <SettingRow
              ref={pages.rowRef('folder')}
              icon={IconFolder}
              label={<Trans>Folder</Trans>}
              disabled={!saved}
              value={saved && (current.path || t`Not set`)}
              onOpen={() => pages.open('folder')}
            />
            <SettingRow
              ref={pages.rowRef('interval')}
              icon={IconClock}
              label={<Trans>Check every</Trans>}
              disabled={!saved}
              value={saved && <Plural value={minutes} one="# minute" other="# minutes" />}
              onOpen={() => pages.open('interval')}
            />
            <SettingRow
              ref={pages.rowRef('files')}
              icon={IconCopy}
              label={<Trans>Files</Trans>}
              disabled={!saved}
              value={saved && placements.find((p) => p.value === current.placement)?.label}
              onOpen={() => pages.open('files')}
            />
          </SettingsRows>
        )}
        {pages.page === 'folder' && (
          <SettingsRowsDrillPage title={<Trans>Folder</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRowsBlock>
              <Group gap="sm" wrap="nowrap" align="flex-end">
                <TextInput
                  style={{ flex: 1 }}
                  label={t`Folder`}
                  description={t`A folder on the server. It must not hold a root folder.`}
                  value={current.path ?? ''}
                  onChange={(e) => patch({ path: e.currentTarget.value })}
                />
                <Button variant="default" leftSection={<IconFolderSearch size={16} />} onClick={() => setBrowsing(true)}>
                  <Trans>Browse</Trans>
                </Button>
              </Group>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'interval' && (
          <SettingsRowsDrillPage title={<Trans>Check every</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRows>
              <SettingRow
                label={t`Check every (minutes)`}
                hint={t`A file is only touched once its size stayed the same across two checks.`}
                control={
                  <SettingsNumberInput
                    min={1}
                    max={1440}
                    value={minutes}
                    onChange={(v) => patch({ intervalMinutes: v })}
                  />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'files' && (
          <SettingsRowsDrillPage title={<Trans>Files</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRowsBlock>
              <div className="settings-drill-choices">
                <DrillChoices
                  label={t`Files`}
                  value={current.placement}
                  options={placements}
                  onPick={(v) => patch({ placement: v === 'move' ? 'move' : 'copy' })}
                />
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
      {saved?.enabled && (
        <SettingsRowsBlock>
          <Group justify="space-between" wrap="wrap" gap="sm">
            <Text size="sm" c={status?.lastError ? 'var(--danger)' : 'var(--ink-2)'}>
              {status?.lastError ? (
                <Trans>Maki couldn't read the drop folder: {status.lastError}</Trans>
              ) : status?.lastRunAt ? (
                <Trans>Last checked {formatDateTime(status.lastRunAt)}.</Trans>
              ) : (
                <Trans>Not checked yet.</Trans>
              )}{' '}
              {pendingCount > 0 && (
                <Link to="/import?mode=manual">
                  <Plural value={pendingCount} one="# item waits for review" other="# items wait for review" />
                </Link>
              )}
            </Text>
            <Button
              size="xs"
              variant="default"
              leftSection={<IconRefresh size={16} />}
              loading={run.isPending}
              disabled={dirty}
              onClick={() => run.mutate()}
            >
              <Trans>Check now</Trans>
            </Button>
          </Group>
        </SettingsRowsBlock>
      )}
      <FolderBrowserModal
        opened={browsing}
        onClose={() => setBrowsing(false)}
        onSelect={(path) => patch({ path })}
        initialPath={current.path ?? undefined}
      />
    </SettingsSection>
  )
}
