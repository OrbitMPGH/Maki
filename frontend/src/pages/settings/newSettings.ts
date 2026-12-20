import { createContext, useContext, useMemo, type ReactNode } from 'react'
import { useSystemStatus, type SystemStatus } from '../../api/hooks'
import type { SettingsEntry, SettingsSince } from './registry'

function core(version: string): number[] {
  return version.split(/[-+]/)[0].split('.').map((part) => Number.parseInt(part, 10) || 0)
}

function compareCore(a: string, b: string): number {
  const [x, y] = [core(a), core(b)]
  for (let i = 0; i < Math.max(x.length, y.length); i++) {
    const d = (x[i] ?? 0) - (y[i] ?? 0)
    if (d !== 0) return d
  }
  return 0
}

export function isNewSince(since: SettingsSince | undefined, status: SystemStatus | undefined): boolean {
  if (!since || !status?.upgradedFrom) return false
  if (since === 'next') return true
  return compareCore(since, status.upgradedFrom) > 0 && compareCore(since, status.version) <= 0
}

export function useNewSettingIds(entries: SettingsEntry[]): ReadonlySet<string> {
  const status = useSystemStatus().data
  return useMemo(() => new Set(entries.filter((e) => isNewSince(e.since, status)).map((e) => e.id)), [entries, status])
}
export const NewSettingsContext = createContext<ReadonlySet<string>>(new Set())

export function useNewSettingSet(): ReadonlySet<string> { return useContext(NewSettingsContext) }

export function useIsNewSetting(id: string): boolean { return useContext(NewSettingsContext).has(id) }
export const SettingsFocusContext = createContext<{ note?: ReactNode } | null>(null)

export function newControlMark(newIds: ReadonlySet<string>, ...ids: string[]) { return ids.some((id) => newIds.has(id)) ? { 'data-new-control': '' } : {} }

export function useNewControlMark(...ids: string[]) { return newControlMark(useContext(NewSettingsContext), ...ids) }
