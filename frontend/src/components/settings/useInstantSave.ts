import { useEffect, useLayoutEffect, useMemo, useState, useSyncExternalStore } from 'react'
import { t } from '@lingui/core/macro'
import { ApiError, isOfflineUnavailable, isServerUnreachable } from '../../api/client'
import { toastDuration } from '../../lib/a11yPrefs'
import { announce } from '../../lib/announce'
import { notifications } from '../../lib/toast'
import { InstantSaver, shownValue, type InstantSaverOptions, type SavePhase } from './instantSaver'

const SAVED_MS = 2000

/** What a control says about its last save. `SettingRow` and `SaveCue` draw it. */
export interface SaveCueState {
  phase: SavePhase
  /** One sentence on why it was not saved. */
  reason?: string
  /** The stored value only counts after a restart. Shown until Maki has restarted. */
  waitsForRestart?: boolean
  undo?: () => void
  retry?: () => void
  /** Keep the cue up while the pointer or focus is on it. */
  hold: () => void
  release: () => void
}

export function saveErrorReason(error: unknown): string {
  // Anything that is not an ApiError but a failed fetch carries the browser's own English text.
  const unanswered = error instanceof ApiError ? isServerUnreachable(error) : error instanceof TypeError
  if (unanswered && !isOfflineUnavailable(error)) return t`Maki did not answer.`
  return error instanceof Error ? error.message : String(error)
}

/**
 * Saves one setting the moment it changes: a switch, a short choice, an order, or a small number
 * with minus and plus (give that one `settleMs`). Hand `value` and `change` to the control and `cue`
 * to its `SettingRow`.
 *
 * `save` returns its promise (`mutateAsync`, never `mutate`), or nothing when it is stored on this
 * device. Its mutation needs `meta: { silent: true }`, since the row says what went wrong. When
 * several controls share one record, save through `useSaveSettingsRecord`, so two rows saving at once
 * cannot undo each other. Two controls that write the same field share one `useInstantSave`: with one
 * each, the older Undo would take back the newer change (`TorrentLifecycleFields`).
 */
export function useInstantSave<T>({
  value,
  save,
  settleMs = 0,
  waitsForRestart = false,
}: {
  /** The stored value. */
  value: T
  save: (value: T) => unknown
  settleMs?: number
  waitsForRestart?: boolean
}) {
  const options: InstantSaverOptions<T> = {
    value,
    save,
    settleMs,
    linger: () => toastDuration(SAVED_MS),
    onSettled: (ok, seen, error) => {
      if (ok) {
        announce(t`Saved`)
        return
      }
      const reason = saveErrorReason(error)
      const message = t`Not saved. ${reason}`
      // The row that would say it has closed, so a toast does.
      if (seen) announce(message)
      else notifications.show({ message, color: 'var(--danger)' })
    },
  }
  const [saver] = useState(() => new InstantSaver<T>(options))
  useLayoutEffect(() => {
    saver.options = options
  })
  useEffect(() => saver.flush, [saver])
  const state = useSyncExternalStore(saver.subscribe, saver.getState)

  const cue = useMemo<SaveCueState>(
    () => ({
      phase: state.phase,
      reason: state.phase === 'failed' ? saveErrorReason(state.error) : undefined,
      waitsForRestart,
      undo: state.canUndo ? saver.undo : undefined,
      retry: state.phase === 'failed' ? saver.retry : undefined,
      hold: saver.hold,
      release: saver.release,
    }),
    [saver, state, waitsForRestart],
  )
  return { value: shownValue(state, value), change: saver.change, cue }
}
