import { useMemo } from 'react'
import { useLingui } from '@lingui/react'
import { useAuth } from '../../auth/AuthProvider'
import { useReaderUsed } from '../../api/reader'
import { glossaryAvailable } from '../../lib/glossary/useGlossary'
import { SETTINGS_ENTRIES, entryVisible } from './registry'

/**
 * The cards this account may see. Everything an admin-only card writes is rejected by the server for
 * anyone else, so listing one would only lead to failed requests. Kavita read sync renders nothing
 * without a Kavita connection, so it is left out until one exists. The manga terms switch does not
 * exist in a Japanese, Korean or Chinese interface, where nothing is explained.
 */
export function useVisibleSettingsEntries() {
  const { me, can } = useAuth()
  const isAdmin = me?.isAdmin ?? false
  const kavitaConfigured = useReaderUsed().data?.kavita ?? false
  const { i18n } = useLingui()
  const glossary = glossaryAvailable(i18n.locale)
  return useMemo(
    () =>
      SETTINGS_ENTRIES.filter(
        (e) =>
          entryVisible(e, isAdmin, can) &&
          (e.id !== 'kavita-sync' || kavitaConfigured) &&
          (e.id !== 'manga-terms' || glossary),
      ),
    [isAdmin, can, kavitaConfigured, glossary],
  )
}
