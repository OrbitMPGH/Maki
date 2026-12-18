import { useState } from 'react'
import { notifications } from '../../lib/toast'
import { t as now } from '@lingui/core/macro'

/**
 * Several cards edit slices of one settings record that saves with one PUT (`useSaveSettingsRecord`).
 * A card reloads its fields only when its own slice changes on the server, so another card saving
 * the same record never wipes edits here. `discarded` forces a reload for Discard.
 *
 * Loads during render, not in an effect: `load` sets the card's own state, and an effect would leave
 * one commit where the fields still hold their defaults and the card reads as unsaved.
 */
export function useSliceSync<S>(slice: S | undefined, load: (slice: S) => void, discarded = 0) {
  const key = slice === undefined ? undefined : JSON.stringify(slice)
  const [synced, setSynced] = useState<{ key: string; discarded: number } | null>(null)
  if (key !== undefined && (synced?.key !== key || synced.discarded !== discarded)) {
    setSynced({ key, discarded })
    load(JSON.parse(key) as S)
  }
}

export const savedToast = () => notifications.show({ message: now`Saved`, color: 'var(--ok)' })
