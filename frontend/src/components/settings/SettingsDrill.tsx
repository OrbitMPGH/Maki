import { useContext, useId, useLayoutEffect, useMemo, useRef, type ReactNode } from 'react'
import { Stack } from '@mantine/core'
import { DrillPanes } from '../ui/DrillPanes'
import { SettingsDrillPageContext, SettingsPaneContext, useDrillBack } from './settingsPlace'
import { useDrillTargets, type DrillTargets } from './settingsTarget'

export { SETTINGS_TARGET_EVENT } from './settingsTarget'

export interface SettingsDrillProps<P extends string = string> extends DrillTargets<P> {
  page: P
  depth: number
  children: ReactNode
}

/**
 * Drill rows inside a Settings card: rows that show a setting's current value on the first page,
 * each opening a page of fields that slides in. The card's own Save covers every page.
 */
export function SettingsDrill<P extends string>({ page, depth, children, ...targets }: SettingsDrillProps<P>) {
  useDrillTargets(page, targets)

  // On a page of a group, Back goes through the drill's pages before it closes that page.
  const pane = useContext(SettingsPaneContext)
  const id = useId()
  const { current: pageBack, register } = useDrillBack()
  const toFirst = useRef(targets.onTarget)
  toFirst.current = targets.onTarget
  useLayoutEffect(() => {
    if (!pane || !(pageBack.current ?? toFirst.current)) return
    pane.report(id, depth, () => (pageBack.current ?? toFirst.current)?.())
    return () => pane.report(id, 0, () => {})
  }, [pane, id, depth, pageBack])
  const forPages = useMemo(() => ({ register }), [register])

  return (
    <div className="settings-drill">
      <SettingsDrillPageContext value={forPages}>
        <DrillPanes page={page} depth={depth} bleed={6}>
          {children}
        </DrillPanes>
      </SettingsDrillPageContext>
    </div>
  )
}

/** The fields on one drill page, inset to line up with the card's other controls. */
export function SettingsDrillPage({ children, ...attrs }: { children: ReactNode; 'data-new-control'?: string }) {
  return (
    <Stack gap="md" className="settings-drill-page" {...attrs}>
      {children}
    </Stack>
  )
}
