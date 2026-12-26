import '../../styles/settings-rows-drill.css'
import { useContext, useId, useLayoutEffect, useMemo, useRef, type ReactNode, type Ref } from 'react'
import { useFocusMark } from '../../pages/settings/newSettings'
import { SettingsPane } from '../../pages/settings/SettingsGroup'
import { DrillBack } from '../ui/DrillPanel'
import { DrillPanes } from '../ui/DrillPanes'
import { SaveCue } from './SaveCue'
import { SettingsDrill, useDrillPageMark, type SettingsDrillProps } from './SettingsDrill'
import {
  SettingsAwayContext,
  SettingsDrillHostContext,
  SettingsDrillPageContext,
  SettingsGroupContext,
  useDrillBack,
  type SettingsDrillHost,
  type SettingsGroupApi,
} from './settingsPlace'
import { useDrillTargets } from './settingsTarget'
import type { SaveCueState } from './useInstantSave'

/**
 * `SettingsDrill` in a section with `panelProps={{ p: 0 }}`: its first page is a `SettingsRows` with
 * a `SettingRow` per page, each opening a `SettingsRowsDrillPage`. In a card that stands as `rows` in a
 * `SettingsGroup` the first page stays there and the others open as pages of the group.
 */
export function SettingsRowsDrill<P extends string>(props: SettingsDrillProps<P>) {
  const host = useContext(SettingsDrillHostContext)
  const group = useContext(SettingsGroupContext)
  if (host && group) return <GroupDrill {...props} host={host} group={group} />
  return (
    <div className="settings-rows-drill">
      <SettingsDrill {...props} />
    </div>
  )
}

function GroupDrill<P extends string>({
  page,
  depth,
  children,
  host,
  group,
  ...targets
}: SettingsDrillProps<P> & { host: SettingsDrillHost; group: SettingsGroupApi }) {
  const key = useId()
  const { show, hide, register: registerPane, forget } = group
  const { entry, owns } = host.place
  const { current: pageBack, register } = useDrillBack()
  const latest = useRef(targets)
  latest.current = targets

  // The card draws one page at a time, so each side keeps what it last got while the other is on screen.
  const open = depth > 0
  const wasOpen = useRef(false)
  const rows = useRef<ReactNode>(null)
  const sheet = useRef<{ page: P; depth: number; node: ReactNode; turn: number } | null>(null)
  if (open) {
    const last = sheet.current
    // Reopening the same page finds it as it was left. Another one starts anew, without sliding inside the page.
    const turn = !last ? 0 : wasOpen.current || last.page === page ? last.turn : last.turn + 1
    sheet.current = { page, depth, node: children, turn }
  } else rows.current = children
  useLayoutEffect(() => {
    wasOpen.current = open
  }, [open])

  const leaving = useRef(false)
  const leave = useRef(() => {
    if (latest.current.onTarget) return latest.current.onTarget()
    leaving.current = true
    pageBack.current?.()
  }).current
  useLayoutEffect(() => {
    if (!leaving.current) return
    if (depth > 0) pageBack.current?.()
    else leaving.current = false
  }, [depth, pageBack])

  useLayoutEffect(() => {
    registerPane(key, { entry, steps: Math.max(0, depth - 1), back: () => pageBack.current?.(), leave })
    if (depth > 0) show(key)
    else hide(key)
  }, [registerPane, show, hide, key, entry, depth, pageBack, leave])
  useLayoutEffect(() => () => forget(key), [forget, key])

  useDrillTargets(page, targets, { owns, toFirst: () => depth > 0 && leave() })

  const { saveLine } = host
  const forPages = useMemo(() => ({ register, hosted: true, saveLine }), [register, saveLine])
  const shown = sheet.current

  return (
    <>
      <div className="settings-rows-drill">
        <div className="settings-drill">{rows.current}</div>
      </div>
      <SettingsPane paneKey={key}>
        {shown && (
          <div className="settings-section settings-rows-drill">
            <SettingsDrillPageContext value={forPages}>
              <DrillPanes key={shown.turn} page={shown.page} depth={shown.depth} bleed={6}>
                {shown.node}
              </DrillPanes>
            </SettingsDrillPageContext>
          </div>
        )}
      </SettingsPane>
    </>
  )
}

/** A page of the drill: the way back, then `SettingsRows` and `SettingsRowsBlock` as in the card itself. */
export function SettingsRowsDrillPage({
  title,
  backRef,
  onBack,
  cue,
  settingId,
  children,
  ...attrs
}: {
  title: ReactNode
  backRef: Ref<HTMLButtonElement>
  onBack: () => void
  /** The answer for a page whose one choice saves at once. */
  cue?: SaveCueState
  /**
   * Registry id of the setting this page is, for one named in the drill's `targetPages`: the page then carries
   * the `setting-{id}` anchor and the New tab's mark. Not for a page whose `SettingRow` already has the id.
   */
  settingId?: string
  children: ReactNode
  'data-new-control'?: string
}) {
  const drill = useContext(SettingsDrillPageContext)
  const away = useContext(SettingsAwayContext)
  const mark = useFocusMark(settingId ?? '')
  const shownWhole = useDrillPageMark()
  const registerBack = drill?.register
  useLayoutEffect(() => registerBack?.(onBack), [registerBack, onBack])
  const saveLine = drill?.saveLine
  return (
    <div id={settingId && !away ? `setting-${settingId}` : undefined} {...mark} {...shownWhole} {...attrs}>
      <div className={drill?.hosted ? 'settings-rows-drill-head settings-page-head' : 'settings-rows-drill-head'} data-dirty={saveLine ? true : undefined}>
        <DrillBack ref={backRef} title={title} onBack={onBack} />
        {cue && <SaveCue cue={cue} />}
        {saveLine && <div className="settings-page-actions">{saveLine}</div>}
      </div>
      {children}
    </div>
  )
}
