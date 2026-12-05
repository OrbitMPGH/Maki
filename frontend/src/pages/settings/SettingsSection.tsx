import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useId,
  useRef,
  useState,
  type ReactNode,
} from 'react'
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

/** Lets nested instant-save controls inside a card flash the section's inline "Saved" cue. */
const SettingsSavedContext = createContext<(() => void) | null>(null)

export function useNotifySettingsSaved(): () => void {
  const notify = useContext(SettingsSavedContext)
  return useCallback(() => notify?.(), [notify])
}

/**
 * Inside a card every field reads label, input, hint. With the hint above the input, fields side by
 * side put their inputs at different heights whenever one hint runs longer than its neighbour's.
 */
const SETTINGS_FIELDS: MantineThemeOverride = {
  components: {
    InputWrapper: { defaultProps: { inputWrapperOrder: ['label', 'input', 'description', 'error'] } },
  },
}

export interface SettingsSectionProps {
  /** Registry id (or a sub-id for a card that shares one entry); the heading is `setting-{id}-title`. */
  id: string
  title: ReactNode
  description?: ReactNode
  /** Controls that belong to the heading row whatever the dirty state: "New profile", a master switch. */
  actions?: ReactNode
  /** Where the card's connection stands, as a StatusDot and a word at the end of the heading row. */
  status?: ReactNode
  dirty?: boolean
  saving?: boolean
  saveDisabled?: boolean
  onSave?: () => void
  onDiscard?: () => void
  /** Monotonic timestamp (e.g. `save.isSuccess ? save.submittedAt : 0`) to flash an inline "Saved" cue. */
  savedAt?: number
  panelProps?: Omit<PanelProps, 'children'>
  children: ReactNode
}

/**
 * One settings group: the title and its explanation above the card, the fields inside it. A group
 * that saves together shows Save and Discard in the heading row only while it holds unsaved edits,
 * and that row sticks under the app header until the section scrolls past, so a field at the
 * bottom of a long group is never a screen away from its Save.
 */
export function SettingsSection({
  id,
  title,
  description,
  actions,
  status,
  dirty,
  saving,
  saveDisabled,
  onSave,
  onDiscard,
  savedAt = 0,
  panelProps,
  children,
}: SettingsSectionProps) {
  const { t } = useLingui()
  const reportId = useId()
  const report = useContext(UnsavedSettingsContext)
  // On the New tab a card shown for one new control keeps Save and Discard, not its own buttons.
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

  // Mark the sticky dirty header while pinned so it can draw a hairline and subtle shadow over scrolled fields.
  useEffect(() => {
    const head = headRef.current
    if (!head) return
    if (!unsaved) {
      delete head.dataset.stuck
      return
    }
    let frame = 0
    const check = () => {
      frame = 0
      const style = getComputedStyle(head)
      const stuck =
        style.position === 'sticky' &&
        head.getBoundingClientRect().top <= (parseFloat(style.top) || 0) + 0.5
      if (stuck) head.dataset.stuck = ''
      else delete head.dataset.stuck
    }
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(check)
    }
    check()
    const stop = onPageScroll(schedule)
    window.addEventListener('resize', schedule)
    return () => {
      cancelAnimationFrame(frame)
      stop()
      window.removeEventListener('resize', schedule)
      delete head.dataset.stuck
    }
  }, [unsaved])

  const showSaved = savedCue && !unsaved

  return (
    <section className="settings-section" aria-labelledby={titleId} data-dirty={unsaved || undefined}>
      <div ref={headRef} className="settings-section-head">
        <h2 id={titleId} className="settings-section-title">
          {title}
          <NewSettingPill id={id} />
        </h2>
        {(status || shownActions || unsaved || showSaved) && (
          <Group gap="xs" wrap="nowrap" className="settings-section-actions">
            {showSaved && (
              <span className="settings-section-saved" aria-hidden="true">
                <IconCheck size={13} aria-hidden />
                <Trans>Saved</Trans>
              </span>
            )}
            {status && <span className="settings-section-status">{status}</span>}
            {shownActions}
            {unsaved && (
              <>
                <span className="save-control-hint">
                  <Trans>Unsaved</Trans>
                </span>
                {onDiscard && (
                  <Button size="xs" variant="subtle" disabled={saving} onClick={onDiscard}>
                    <Trans>Discard</Trans>
                  </Button>
                )}
                <Button size="xs" loading={saving} disabled={saveDisabled} onClick={onSave}>
                  <Trans>Save</Trans>
                </Button>
              </>
            )}
          </Group>
        )}
      </div>
      {shownDescription && (
        <div className="settings-section-desc">
          <SettingsHelp>{shownDescription}</SettingsHelp>
        </div>
      )}
      <Panel {...panelProps}>
        <SettingsSavedContext value={flashSaved}>
          <MantineThemeProvider theme={SETTINGS_FIELDS}>{children}</MantineThemeProvider>
        </SettingsSavedContext>
      </Panel>
    </section>
  )
}
