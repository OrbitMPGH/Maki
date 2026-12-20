import { useEffect, useRef, type ReactNode } from 'react'
import { Stack } from '@mantine/core'
import { DrillPanes } from '../ui/DrillPanes'

export const SETTINGS_TARGET_EVENT = 'maki:settings-target'

export function SettingsDrill({ page, depth, targets = [], onTarget, children }:  { page: string; depth: number; targets?: string[]; onTarget?: () => void; children: ReactNode }) {
  const latest = useRef({ targets, onTarget })
  latest.current = { targets, onTarget }
  useEffect(() => {
    const listener = (event: Event) => {
      const id = (event as CustomEvent<string>).detail
      if (latest.current.targets.includes(id)) latest.current.onTarget?.()
    }
    document.addEventListener(SETTINGS_TARGET_EVENT, listener)
    return () => document.removeEventListener(SETTINGS_TARGET_EVENT, listener)
  }, [])
  return (<div className="settings-drill"> <DrillPanes page={page} depth={depth} bleed={6}> {children} </DrillPanes> </div>)
}

export function SettingsDrillPage({ children, ...attrs }: { children: ReactNode; 'data-new-control'?: string }) {
  return (<Stack gap="md" className="settings-drill-page" {...attrs}> {children} </Stack>)
}
