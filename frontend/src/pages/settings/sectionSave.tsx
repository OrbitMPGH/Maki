import { useCallback, useContext, useEffect, useId, useRef, useState } from 'react'
import { Button, type MantineThemeOverride } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { UnsavedNote, UnsavedSettingsContext } from '../../components/settings/SaveButton'
import { announce } from '../../lib/announce'
import { IconCheck } from '../../lib/icons'
import type { SettingsSectionProps } from './SettingsSection'

const SAVED_CUE_MS = 1600

/**
 * Inside a card every field reads label, input, hint. With the hint above the input, fields side by
 * side put their inputs at different heights whenever one hint runs longer than its neighbour's.
 */
export const SETTINGS_FIELDS: MantineThemeOverride = {
  components: {
    InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } },
  },
}

/** Undo and Retry leave the heading once pressed, so focus goes back into the card. */
export const focusInside = (root: HTMLElement | null) =>
  requestAnimationFrame(() => {
    const panel = root?.querySelector('.panel') ?? root
    const target =
      panel?.querySelector<HTMLElement>('[aria-pressed="true"]') ??
      panel?.querySelector<HTMLElement>('button:not(:disabled), input:not(:disabled)')
    target?.focus({ preventScroll: true })
  })

/** The Save a card shows while something waits, however the card stands, and its word to the page that something does. */
export function useSectionSave({
  dirty,
  unsaved: unsavedFields,
  saveError,
  saving,
  saveDisabled,
  onSave,
  onDiscard,
  savedAt = 0,
}: SettingsSectionProps) {
  const { t } = useLingui()
  const reportId = useId()
  const report = useContext(UnsavedSettingsContext)
  const unsaved = Boolean(dirty && onSave)
  const [savedCue, setSavedCue] = useState(false)
  const savedTimerRef = useRef<number | undefined>(undefined)
  const lastSavedAtRef = useRef(savedAt)

  const flashSaved = useCallback(() => {
    window.clearTimeout(savedTimerRef.current)
    setSavedCue(true)
    announce(t`Saved`)
    savedTimerRef.current = window.setTimeout(() => setSavedCue(false), SAVED_CUE_MS)
  }, [t])

  useEffect(() => () => window.clearTimeout(savedTimerRef.current), [])

  useEffect(() => {
    if (savedAt > 0 && savedAt !== lastSavedAtRef.current) {
      lastSavedAtRef.current = savedAt
      flashSaved()
    }
  }, [savedAt, flashSaved])

  useEffect(() => {
    if (!unsaved) return
    window.clearTimeout(savedTimerRef.current)
    setSavedCue(false)
  }, [unsaved])

  useEffect(() => {
    report?.(reportId, unsaved)
    return () => report?.(reportId, false)
  }, [report, reportId, unsaved])

  return {
    unsaved,
    savedMark: savedCue && !unsaved && (
      <span className="settings-section-saved" aria-hidden="true">
        <IconCheck size={13} aria-hidden />
        <Trans>Saved</Trans>
      </span>
    ),
    saveControls: unsaved && (
      <>
        <UnsavedNote
          unsaved={unsavedFields}
          error={saving ? undefined : saveError}
          fallback={<Trans>Unsaved</Trans>}
        />
        {onDiscard && (
          <Button size="xs" variant="subtle" disabled={saving} onClick={onDiscard}>
            <Trans>Discard</Trans>
          </Button>
        )}
        <Button size="xs" loading={saving} disabled={saveDisabled} onClick={onSave}>
          <Trans>Save</Trans>
        </Button>
      </>
    ),
  }
}
