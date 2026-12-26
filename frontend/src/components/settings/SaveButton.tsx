import '../../styles/settings.css'
import { createContext, useCallback, useContext, useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { Button } from '@mantine/core'
import { Plural, Trans } from '@lingui/react/macro'
import { saveErrorReason } from './useInstantSave'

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

/** Around one card: what it reports then reads `{entry}/{id}`, so the page knows which cards hold something unsaved. */
export function UnsavedOf({ entry, children }: { entry: string; children: ReactNode }) {
  const report = useContext(UnsavedSettingsContext)
  const relay = useCallback((id: string, dirty: boolean) => report?.(`${entry}/${id}`, dirty), [report, entry])
  return <UnsavedSettingsContext value={relay}>{children}</UnsavedSettingsContext>
}

/** Passes on what the forms inside a card or row report, and knows itself whether any of them holds something unsaved. */
export function useUnsavedInside() {
  const report = useContext(UnsavedSettingsContext)
  const ids = useRef(new Set<string>())
  const [unsaved, setUnsaved] = useState(false)
  const relay = useCallback(
    (id: string, dirty: boolean) => {
      if (dirty) ids.current.add(id)
      else ids.current.delete(id)
      setUnsaved(ids.current.size > 0)
      report?.(id, dirty)
    },
    [report],
  )
  return [unsaved, relay] as const
}

/**
 * What a card's Save is about: the one field that is not saved, how many when there are more, or in
 * red why the last try failed. Without names it only says that something is unsaved.
 */
export function UnsavedNote({ unsaved = [], error, fallback }: { unsaved?: string[]; error?: unknown; fallback: ReactNode }) {
  const [name] = unsaved
  const reason = error ? saveErrorReason(error) : undefined
  return (
    <span className="save-control-hint" data-failed={error ? true : undefined} role={error ? 'alert' : undefined}>
      <span>
        {error ? (
          <Trans>Not saved. {reason}</Trans>
        ) : unsaved.length === 1 ? (
          <Trans comment="A field in a settings card, by its label: Size per file is not saved">{name} is not saved</Trans>
        ) : unsaved.length > 1 ? (
          <Plural value={unsaved.length} one="# change is not saved" other="# changes are not saved" />
        ) : (
          fallback
        )}
      </span>
    </span>
  )
}

/**
 * The one Save control for settings cards whose fields save together. Quiet while nothing has
 * changed, filled with an "Unsaved changes" note once something has, and Discard beside it when
 * `onDiscard` is given. `dirty` left undefined is for a card that cannot tell, which keeps the
 * button enabled. `unsaved` names the changed fields by their labels, and `error` is why the last
 * save failed, for a form that shows it here instead of in a toast.
 */
export function SaveButton({
  dirty,
  loading,
  disabled,
  onClick,
  onDiscard,
  unsaved,
  error,
}: {
  dirty?: boolean
  loading?: boolean
  disabled?: boolean
  onClick: () => void
  /** Puts the fields back to their saved values. */
  onDiscard?: () => void
  unsaved?: string[]
  error?: unknown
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
        <UnsavedNote unsaved={unsaved} error={loading ? undefined : error} fallback={<Trans>Unsaved changes</Trans>} />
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
