import { useLingui } from '@lingui/react/macro'
import type { BackupInfo } from '../../api/hooks'

export const latestBackup = (backups: BackupInfo[] | undefined) =>
  (backups ?? []).reduce<BackupInfo | undefined>(
    (best, b) => (!best || b.manifest.createdUtc > best.manifest.createdUtc ? b : best),
    undefined,
  )

export function useBackupKind() {
  const { t } = useLingui()
  return (kind: string) =>
    kind === 'auto' ? t`Automatic` : kind === 'manual' ? t`Manual` : kind === 'scheduled' ? t`Scheduled` : kind
}
