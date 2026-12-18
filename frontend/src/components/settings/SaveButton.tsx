import '../../styles/settings.css'
import { createContext, useContext, useEffect, useId } from 'react'
import { Button } from '@mantine/core'
import { Trans } from '@lingui/react/macro'

/** Collects which settings cards hold unsaved edits, so the page can warn before dropping them. */
export const UnsavedSettingsContext = createContext<((id: string, dirty: boolean) => void) | null>(null)

/** For editors that are not a settings card or a SaveButton: reports `dirty` while mounted. */
export function useReportUnsaved(dirty: boolean) {
  const id = useId()
  const report = useContext(UnsavedSettingsContext)
  useEffect(() => {
    report?.(id, dirty)
    return () => report?.(id, false)
  }, [report, id, dirty])
}

/**
 * The one Save control for settings cards whose fields save together. Quiet while nothing has
 * changed, filled with an "Unsaved changes" note once something has, and Discard beside it when
 * `onDiscard` is given. `dirty` left undefined is for a card that cannot tell, which keeps the
 * button enabled.
 */
export function SaveButton({
  dirty,
  loading,
  disabled,
  onClick,
  onDiscard,
}: {
  dirty?: boolean
  loading?: boolean
  disabled?: boolean
  onClick: () => void
  /** Puts the fields back to their saved values. */
  onDiscard?: () => void
}) {
  const id = useId()
  const report = useContext(UnsavedSettingsContext)

  useEffect(() => {
    report?.(id, dirty === true)
    return () => report?.(id, false)
  }, [report, id, dirty])

  return (
    <span className="save-control">
      {dirty && (
        <span className="save-control-hint">
          <Trans>Unsaved changes</Trans>
        </span>
      )}
      {dirty && onDiscard && (
        <Button variant="subtle" disabled={loading} onClick={onDiscard}>
          <Trans>Discard</Trans>
        </Button>
      )}
      <Button
        variant={dirty === false ? 'default' : 'filled'}
        disabled={dirty === false || disabled}
        loading={loading}
        onClick={onClick}
      >
        <Trans>Save</Trans>
      </Button>
    </span>
  )
}
