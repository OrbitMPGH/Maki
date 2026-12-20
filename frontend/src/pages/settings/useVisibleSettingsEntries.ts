import { useMemo } from 'react'
import { useAuth } from '../../auth/AuthProvider'
import { useReaderUsed } from '../../api/reader'
import { SETTINGS_ENTRIES, entryVisible } from './registry'

export function useVisibleSettingsEntries() {
  const { me, can } = useAuth()
  const isAdmin = me?.isAdmin ?? false
  const kavitaConfigured = useReaderUsed().data?.kavita ?? false
  return useMemo(() => SETTINGS_ENTRIES.filter((e) => entryVisible(e, isAdmin, can) && (e.id !== 'kavita-sync' || kavitaConfigured)), [isAdmin, can, kavitaConfigured])
}
