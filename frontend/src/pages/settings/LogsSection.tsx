import { useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { Button, Group, Switch, Text } from '@mantine/core'
import { IconDownload, IconFileText } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { SettingsSection } from './SettingsSection'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingSelect } from '../../components/settings/SettingControls'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { stillWaiting } from '../../components/settings/useWaitingFields'
import { LogViewerModal } from '../../components/settings/LogViewerModal'
import { MonoValue } from '../../components/ui/MonoValue'
import {
  downloadLogs,
  useLogSettings,
  useSaveLogSettings,
  type HttpRequestLogMode,
  type LogLevelName,
  type LogSettings,
} from '../../api/logs'

export function LogsSection() {
  const { t } = useLingui()
  const { data: saved } = useLogSettings()
  const save = useSaveLogSettings()
  // Only the typed numbers wait for Save; the choices above them save on their own.
  const [draft, setDraft] = useState<Partial<Pick<LogSettings, 'fileSizeMb' | 'retainedFiles' | 'slowRequestMs'>>>({})
  const [viewing, setViewing] = useState(false)

  const current = saved && { ...saved, ...draft }
  const unsaved = saved
    ? [
        current!.fileSizeMb !== saved.fileSizeMb && t`Size per file (MB)`,
        current!.retainedFiles !== saved.retainedFiles && t`Files to keep`,
        current!.slowRequestMs !== saved.slowRequestMs && t`Slow request (ms)`,
      ].filter((name) => name !== false)
    : []

  const logDir = saved?.logDir

  return (
    <SettingsSection
      id="logs"
      title={<Trans>Logs</Trans>}
      dirty={unsaved.length > 0}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        setDraft({})
        save.reset()
      }}
      onSave={() => save.mutate(draft, { onSuccess: () => setDraft((d) => stillWaiting(d, draft)) })}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsBlock>
        <Group gap="sm" justify="space-between" wrap="wrap">
          {logDir ? (
            <Text size="sm" c="var(--ink-3)" miw={0}>
              <Trans>
                Saved in <MonoValue value={logDir} copy />
              </Trans>
            </Text>
          ) : (
            <span />
          )}
          <Group gap="xs">
            <Button size="xs" variant="light" leftSection={<IconFileText size={16} />} onClick={() => setViewing(true)}>
              <Trans>Open log viewer</Trans>
            </Button>
            <Button
              size="xs"
              variant="default"
              leftSection={<IconDownload size={16} />}
              onClick={() =>
                void downloadLogs().catch((e: Error) =>
                  notifications.show({ message: e.message, color: 'var(--danger)' }),
                )
              }
            >
              <Trans>Download all</Trans>
            </Button>
          </Group>
        </Group>
      </SettingsRowsBlock>

      {saved && current && (
        <SettingsRows>
          <LogChoices saved={saved} />
          <SettingRow
            label={t`Size per file (MB)`}
            hint={t`A new file starts each day, or sooner when one reaches this size.`}
            control={
              <SettingsNumberInput
                min={1}
                max={1024}
                value={current.fileSizeMb}
                onChange={(fileSizeMb) => setDraft((d) => ({ ...d, fileSizeMb }))}
              />
            }
          />
          <SettingRow
            label={t`Files to keep`}
            hint={t`Older files are deleted.`}
            control={
              <SettingsNumberInput
                min={1}
                max={365}
                value={current.retainedFiles}
                onChange={(retainedFiles) => setDraft((d) => ({ ...d, retainedFiles }))}
              />
            }
          />
          <SettingRow
            label={t`Slow request (ms)`}
            hint={t`Slower requests are logged as warnings.`}
            control={
              <SettingsNumberInput
                min={1}
                max={600000}
                step={100}
                value={current.slowRequestMs}
                onChange={(slowRequestMs) => setDraft((d) => ({ ...d, slowRequestMs }))}
              />
            }
          />
        </SettingsRows>
      )}

      <LogViewerModal opened={viewing} onClose={() => setViewing(false)} />
    </SettingsSection>
  )
}

/** The rows that save at once. Their own mutation, so the heading's Save does not spin for them. */
function LogChoices({ saved }: { saved: LogSettings }) {
  const { t } = useLingui()
  const { mutateAsync } = useSaveLogSettings()
  const level = useInstantSave<LogLevelName>({
    value: saved.level === 'Verbose' ? 'Debug' : saved.level === 'Fatal' ? 'Error' : saved.level,
    save: (next) => mutateAsync({ level: next }),
  })
  const requests = useInstantSave<HttpRequestLogMode>({
    value: saved.httpRequests,
    save: (httpRequests) => mutateAsync({ httpRequests }),
  })
  const accessLog = useInstantSave({
    value: saved.accessLog,
    save: (next) => mutateAsync({ accessLog: next }),
    waitsForRestart: saved.accessLog !== !!saved.accessLogRunning,
  })
  return (
    <>
      <SettingRow
        label={t`Log level`}
        cue={level.cue}
        control={
          <SettingSelect
            data={[
              { value: 'Debug', label: t({ message: 'Debug', context: 'log level' }) },
              { value: 'Information', label: t({ message: 'Information', context: 'log level' }) },
              { value: 'Warning', label: t({ message: 'Warning', context: 'log level' }) },
              { value: 'Error', label: t({ message: 'Error', context: 'log level' }) },
            ]}
            value={level.value}
            onChange={(next) => level.change(next as LogLevelName)}
          />
        }
      />
      <SettingRow
        label={t`Request logging`}
        cue={requests.cue}
        control={
          <SettingSelect
            data={[
              { value: 'Off', label: t`Failures and slow requests` },
              { value: 'Minimal', label: t`Changes, failures and slow requests` },
              { value: 'Full', label: t`Every request` },
            ]}
            value={requests.value}
            onChange={(next) => requests.change(next as HttpRequestLogMode)}
          />
        }
      />
      <SettingRow
        label={t`Access log`}
        hint={t`Writes every request to access-*.log for CrowdSec or fail2ban. Applies after a restart.`}
        cue={accessLog.cue}
        control={<Switch checked={accessLog.value} onChange={(e) => accessLog.change(e.currentTarget.checked)} />}
      />
    </>
  )
}
