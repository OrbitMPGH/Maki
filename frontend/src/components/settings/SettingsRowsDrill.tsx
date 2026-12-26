import '../../styles/settings-rows-drill.css'
import type { ComponentProps, ReactNode, Ref } from 'react'
import { DrillBack } from '../ui/DrillPanel'
import { SaveCue } from './SaveCue'
import { SettingsDrill } from './SettingsDrill'
import type { SaveCueState } from './useInstantSave'

/**
 * `SettingsDrill` in a section with `panelProps={{ p: 0 }}`: its first page is a `SettingsRows` with
 * a `SettingRow` per page, each opening a `SettingsRowsDrillPage`.
 */
export function SettingsRowsDrill(props: ComponentProps<typeof SettingsDrill>) {
  return (
    <div className="settings-rows-drill">
      <SettingsDrill {...props} />
    </div>
  )
}

/** A page of the drill: the way back, then `SettingsRows` and `SettingsRowsBlock` as in the card itself. */
export function SettingsRowsDrillPage({
  title,
  backRef,
  onBack,
  cue,
  children,
  ...attrs
}: {
  title: ReactNode
  backRef: Ref<HTMLButtonElement>
  onBack: () => void
  /** The answer for a page whose one choice saves at once. */
  cue?: SaveCueState
  children: ReactNode
  'data-new-control'?: string
}) {
  return (
    <div {...attrs}>
      <div className="settings-rows-drill-head">
        <DrillBack ref={backRef} title={title} onBack={onBack} />
        {cue && <SaveCue cue={cue} />}
      </div>
      {children}
    </div>
  )
}
