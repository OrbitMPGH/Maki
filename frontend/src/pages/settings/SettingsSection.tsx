import { useContext, useEffect, useRef, type ReactNode } from 'react'
import { Group, MantineThemeProvider } from '@mantine/core'
import type { Icon } from '../../lib/icons'
import { Panel, type PanelProps } from '../../components/ui/Panel'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { MarkedText } from '../../components/settings/MarkedText'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { SaveCue, saveCueSays } from '../../components/settings/SaveCue'
import { SettingsGroupContext, SettingsPlaceContext } from '../../components/settings/settingsPlace'
import type { SaveCueState } from '../../components/settings/useInstantSave'
import { onPageScroll } from '../../lib/pageScroll'
import { useLabel } from '../../i18n-context'
import { SettingsFocusContext } from './newSettings'
import { PlacedSection } from './PlacedSection'
import { SETTINGS_ENTRIES } from './registry'
import { SETTINGS_FIELDS, focusInside, useSectionSave } from './sectionSave'

export interface SettingsSectionProps {
  /** Registry id (or a sub-id for a card that shares one entry); the heading is `setting-{id}-title`. */
  id: string
  title: ReactNode
  description?: ReactNode
  /** Controls that belong to the heading row whatever the dirty state: "New profile", a master switch. */
  actions?: ReactNode
  /** Where the card's connection stands, as a StatusDot and a word at the end of the heading row. */
  status?: ReactNode
  /** For a card that is one control and saves at once, such as an order or a row of tiles. Rows say it themselves. */
  cue?: SaveCueState
  dirty?: boolean
  /** Labels of the fields that wait for Save and have changed. The heading names them. */
  unsaved?: string[]
  /** Why the last Save failed, said in the heading in place of a toast. */
  saveError?: unknown
  saving?: boolean
  saveDisabled?: boolean
  onSave?: () => void
  onDiscard?: () => void
  /** Monotonic timestamp (e.g. `save.isSuccess ? save.submittedAt : 0`) to flash an inline "Saved" cue. */
  savedAt?: number
  panelProps?: Omit<PanelProps, 'children'>
  /** The three below are for a card that stands as one row in a `SettingsGroup`, as `page` or `fold`. */
  icon?: Icon
  /** What is set now, in a few words: "2 chapters at once, up to 5 attempts". Stored, never typed (`SettingsSummary`). */
  summary?: ReactNode
  /** The grey line under the row's title. */
  hint?: ReactNode
  children: ReactNode
}

/**
 * One settings group: the title and its explanation above the card, the fields inside it. A group
 * that saves together shows Save and Discard in the heading row only while it holds unsaved edits,
 * and that row sticks under the app header until the section scrolls past, so a field at the
 * bottom of a long group is never a screen away from its Save.
 *
 * Only typed values wait: text, numbers, passwords, and switches that belong to a form with one. A
 * switch, a short choice and an order save at once through `useInstantSave` and answer in their own
 * row, so `dirty` and `onDiscard` cover the waiting fields alone.
 *
 * In a `SettingsPlace` it stands as that place wants it, and saves in the same way (`PlacedSection`).
 */
export function SettingsSection(props: SettingsSectionProps) {
  const place = useContext(SettingsPlaceContext)
  const group = useContext(SettingsGroupContext)
  return place && group ? <PlacedSection {...props} place={place} group={group} /> : <SectionCard {...props} />
}

function SectionCard(props: SettingsSectionProps) {
  const { id, title, description, actions, status, cue, panelProps, children } = props
  // A card reduced to some of its controls keeps Save and Discard, not its own buttons.
  const focus = useContext(SettingsFocusContext)
  const reduced = focus?.ids != null
  const shownActions = reduced ? null : actions
  const shownDescription = reduced ? focus.note : description
  const note = reduced ? undefined : focus?.note
  const renderLabel = useLabel()
  const entry = focus?.query ? SETTINGS_ENTRIES.find((e) => e.id === id) : undefined
  const { unsaved, savedMark, saveControls } = useSectionSave(props)
  const titleId = `setting-${id}-title`
  const sectionRef = useRef<HTMLElement>(null)
  const headRef = useRef<HTMLDivElement>(null)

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

  const said = saveCueSays(cue)

  return (
    <section ref={sectionRef} className="settings-section" aria-labelledby={titleId} data-dirty={unsaved || undefined}>
      <div ref={headRef} className="settings-section-head">
        <h2 id={titleId} className="settings-section-title">
          {entry ? <MarkedText text={renderLabel(entry.title)} query={focus?.query} /> : title}
          <NewSettingPill id={id} />
        </h2>
        {(status || said || shownActions || unsaved || savedMark) && (
          <Group gap="xs" wrap="nowrap" className="settings-section-actions">
            {savedMark}
            {cue && said && <SaveCue cue={cue} onActed={() => focusInside(sectionRef.current)} />}
            {status && <span className="settings-section-status">{status}</span>}
            {shownActions}
            {saveControls}
          </Group>
        )}
      </div>
      {(shownDescription || note) && (
        <div className="settings-section-desc">
          {note && <SettingsHelp>{note}</SettingsHelp>}
          {shownDescription && <SettingsHelp>{shownDescription}</SettingsHelp>}
        </div>
      )}
      <Panel {...panelProps}>
        <MantineThemeProvider theme={SETTINGS_FIELDS}>{children}</MantineThemeProvider>
      </Panel>
    </section>
  )
}
