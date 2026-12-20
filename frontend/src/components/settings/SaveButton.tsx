import '../../styles/settings.css'
import { createContext, useContext, useEffect, useId } from 'react'
import { Button } from '@mantine/core'
import { Trans } from '@lingui/react/macro'

export const UnsavedSettingsContext = createContext<((id: string, dirty: boolean) => void) | null>(null)

export function useReportUnsaved(dirty: boolean) {
  const id = useId()
  const report = useContext(UnsavedSettingsContext)
  useEffect(() => { report?.(id, dirty); return () => report?.(id, false) }, [report, id, dirty])
}

export function SaveButton({ dirty, loading, disabled, onClick, onDiscard }:  { dirty?: boolean; loading?: boolean; disabled?: boolean; onClick: () => void; onDiscard?: () => void }) {
  const id = useId()
  const report = useContext(UnsavedSettingsContext)
  useEffect(() => { report?.(id, dirty === true); return () => report?.(id, false) }, [report, id, dirty])
  return (
    <span className="save-control">
      {dirty && (<span className="save-control-hint"><Trans>Unsaved changes</Trans></span>)}
      {dirty && onDiscard && (<Button variant="subtle" disabled={loading} onClick={onDiscard}><Trans>Discard</Trans></Button>)}
      <Button variant={dirty === false ? 'default' : 'filled'} disabled={dirty === false || disabled} loading={loading} onClick={onClick}><Trans>Save</Trans></Button>
    </span>
  )
}
