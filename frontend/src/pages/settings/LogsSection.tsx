import { useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { Button, Group, Select, Stack, Switch, Text } from '@mantine/core'
import { IconDownload, IconFileText } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { SettingsSection } from './SettingsSection'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { LogViewerModal } from '../../components/settings/LogViewerModal'
import { MonoValue } from '../../components/ui/MonoValue'
import { Note } from '../../components/ui/Note'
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
  const [draft, setDraft] = useState<LogSettings | null>(null)
  const [viewing, setViewing] = useState(false)

  const current = draft ?? saved
  const dirty =
    !!draft &&
    !!saved &&
    (draft.level !== saved.level ||
      draft.httpRequests !== saved.httpRequests ||
      draft.slowRequestMs !== saved.slowRequestMs ||
      draft.fileSizeMb !== saved.fileSizeMb ||
      draft.retainedFiles !== saved.retainedFiles ||
      draft.accessLog !== saved.accessLog)

  const change = (patch: Partial<LogSettings>) => {
    if (current) setDraft({ ...current, ...patch })
  }

  const restartPending = !!saved && saved.accessLog !== !!saved.accessLogRunning
  const logDir = saved?.logDir

  return (
    <SettingsSection
      id="logs"
      title={<Trans>Logs</Trans>}
      dirty={dirty}
      saving={save.isPending}
      onDiscard={() => setDraft(null)}
      onSave={() => {
        if (!draft) return
        save.mutate(draft, {
          onSuccess: () => {
            setDraft(null)
            notifications.show({ message: now`Saved`, color: 'var(--ok)' })
          },
          onError: (e) => notifications.show({ message: e.message, color: 'var(--danger)' }),
        })
      }}
    >
      <Stack>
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

        {current && (
          <>
            <div className="settings-field-grid" data-pairs>
              <Select
                label={t`Log level`}
                data={[
                  { value: 'Debug', label: t({ message: 'Debug', context: 'log level' }) },
                  { value: 'Information', label: t({ message: 'Information', context: 'log level' }) },
                  { value: 'Warning', label: t({ message: 'Warning', context: 'log level' }) },
                  { value: 'Error', label: t({ message: 'Error', context: 'log level' }) },
                ]}
                value={current.level === 'Verbose' ? 'Debug' : current.level === 'Fatal' ? 'Error' : current.level}
                onChange={(v) => v && change({ level: v as LogLevelName })}
                allowDeselect={false}
              />
              <Select
                label={t`Request logging`}
                data={[
                  { value: 'Off', label: t`Failures and slow requests` },
                  { value: 'Minimal', label: t`Changes, failures and slow requests` },
                  { value: 'Full', label: t`Every request` },
                ]}
                value={current.httpRequests}
                onChange={(v) => v && change({ httpRequests: v as HttpRequestLogMode })}
                allowDeselect={false}
              />
              <SettingsNumberInput
                label={t`Size per file (MB)`}
                description={t`A new file starts each day, or sooner when one reaches this size.`}
                min={1}
                max={1024}
                value={current.fileSizeMb}
                onChange={(fileSizeMb) => change({ fileSizeMb })}
              />
              <SettingsNumberInput
                label={t`Files to keep`}
                description={t`Older files are deleted.`}
                min={1}
                max={365}
                value={current.retainedFiles}
                onChange={(retainedFiles) => change({ retainedFiles })}
              />
              <SettingsNumberInput
                label={t`Slow request (ms)`}
                description={t`Slower requests are logged as warnings.`}
                min={1}
                max={600000}
                step={100}
                value={current.slowRequestMs}
                onChange={(slowRequestMs) => change({ slowRequestMs })}
              />
              <Switch
                label={t`Access log`}
                description={t`Writes every request to access-*.log for CrowdSec or fail2ban. Applies after a restart.`}
                checked={current.accessLog}
                onChange={(e) => change({ accessLog: e.currentTarget.checked })}
              />
            </div>
            {restartPending && (
              <Note>
                <Trans>Restart Maki to apply the access log change.</Trans>
              </Note>
            )}
          </>
        )}
      </Stack>

      <LogViewerModal opened={viewing} onClose={() => setViewing(false)} />
    </SettingsSection>
  )
}
