import { createContext, useCallback, useContext, useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { Button, Group, MantineThemeProvider, type MantineThemeOverride } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconCheck } from '../../lib/icons'
import { Panel, type PanelProps } from '../../components/ui/Panel'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { UnsavedSettingsContext } from '../../components/settings/SaveButton'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { announce } from '../../lib/announce'
import { onPageScroll } from '../../lib/pageScroll'
import { SettingsFocusContext } from './newSettings'

const SAVED_CUE_MS = 1600
const SettingsSavedContext = createContext<(() => void) | null>(null)

export function useNotifySettingsSaved(): () => void { const notify = useContext(SettingsSavedContext); return useCallback(() => notify?.(), [notify]) }
const SETTINGS_FIELDS: MantineThemeOverride = { components: { InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } } } }
export interface SettingsSectionProps {
  id: string; title: ReactNode; description?: ReactNode; actions?: ReactNode; status?: ReactNode; dirty?: boolean; saving?: boolean;
  saveDisabled?: boolean; onSave?: () => void; onDiscard?: () => void; savedAt?: number; panelProps?: Omit<PanelProps, 'children'>;
  children: ReactNode;
}

export function SettingsSection({ id, title, description, actions, status, dirty, saving, saveDisabled, onSave, onDiscard, savedAt = 0, panelProps, children }: SettingsSectionProps) {
  const { t } = useLingui()
  const reportId = useId()
  const report = useContext(UnsavedSettingsContext)
  const focus = useContext(SettingsFocusContext)
  const shownActions = focus ? null : actions
  const shownDescription = focus ? focus.note : description
  const unsaved = Boolean(dirty && onSave)
  const titleId = `setting-${id}-title`
  const headRef = useRef<HTMLDivElement>(null)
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
    if (savedAt > 0 && savedAt !== lastSavedAtRef.current) { lastSavedAtRef.current = savedAt; flashSaved() }
  }, [savedAt, flashSaved])
  useEffect(() => {
    if (!unsaved) return
    window.clearTimeout(savedTimerRef.current)
    setSavedCue(false)
  }, [unsaved])
  useEffect(() => { report?.(reportId, unsaved); return () => report?.(reportId, false) }, [report, reportId, unsaved])
  useEffect(() => {
    const head = headRef.current
    if (!head) return
    if (!unsaved) { delete head.dataset.stuck; return }
    let frame = 0
    const check = () => {
      frame = 0
      const style = getComputedStyle(head)
      const stuck = style.position === 'sticky' && head.getBoundingClientRect().top <= (parseFloat(style.top) || 0) + 0.5
      if (stuck) head.dataset.stuck = ''
      else delete head.dataset.stuck
    }
    const schedule = () => { if (!frame) frame = requestAnimationFrame(check) }
    check()
    const stop = onPageScroll(schedule)
    window.addEventListener('resize', schedule)
    return () => { cancelAnimationFrame(frame); stop(); window.removeEventListener('resize', schedule); delete head.dataset.stuck }
  }, [unsaved])
  const showSaved = savedCue && !unsaved
  return (
    <section className="settings-section" aria-labelledby={titleId} data-dirty={unsaved || undefined}>
      <div ref={headRef} className="settings-section-head">
        <h2 id={titleId} className="settings-section-title"> {title} <NewSettingPill id={id} /> </h2>
        {(status || shownActions || unsaved || showSaved) && (
          <Group gap="xs" wrap="nowrap" className="settings-section-actions">
            {showSaved && (<span className="settings-section-saved" aria-hidden="true"><IconCheck size={13} aria-hidden /><Trans>Saved</Trans></span>)}
            {status && <span className="settings-section-status">{status}</span>}
            {shownActions}
            {unsaved && (
              <>
                <span className="save-control-hint"><Trans>Unsaved</Trans></span>
                {onDiscard && (<Button size="xs" variant="subtle" disabled={saving} onClick={onDiscard}><Trans>Discard</Trans></Button>)}
                <Button size="xs" loading={saving} disabled={saveDisabled} onClick={onSave}><Trans>Save</Trans></Button>
              </>
            )}
          </Group>
        )}
      </div>
      {shownDescription && (<div className="settings-section-desc"> <SettingsHelp>{shownDescription}</SettingsHelp> </div>)}
      <Panel {...panelProps}><SettingsSavedContext value={flashSaved}><MantineThemeProvider theme={SETTINGS_FIELDS}>{children}</MantineThemeProvider></SettingsSavedContext></Panel>
    </section>
  )
}
