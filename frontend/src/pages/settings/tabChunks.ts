import { createElement, lazy, useEffect, useSyncExternalStore, type ComponentType } from 'react'
import { realLoad, skipSpeculativeFetch, warmChunk, whenIdle } from '../../lib/routePreload'
import { SETTINGS_ENTRIES, SETTINGS_ENTRY_ALIASES, SETTINGS_TAB_ALIASES, type SettingsTabKey } from './registry'

type TabSection = ComponentType<{ id: string }>
/** The tab in sections (`SettingsGroup`). `shown` holds the entries this account may see. */
export type TabLayout = ComponentType<{ shown: ReadonlySet<string> }>
interface TabModule {
  /** One card by its entry id. The New tab draws from it too. */
  default: TabSection
  /** Drawn in place of one card after the other on the tab itself. */
  Layout?: TabLayout
}

/**
 * A tab's cards as one lazy chunk. Once the chunk is in, the cards render straight from it, so a tab
 * warmed ahead of the switch never passes through the Suspense fallback.
 */
function tabChunk(load: () => Promise<TabModule>) {
  let resolved: TabModule | null = null
  let pending: Promise<TabModule> | null = null
  const waiting = new Set<() => void>()
  const loadOnce = () => {
    pending ??= load().then(
      (mod) => {
        resolved = mod
        waiting.forEach((tell) => tell())
        return mod
      },
      (err) => {
        pending = null
        throw err
      },
    )
    return pending
  }
  const Lazy = lazy(realLoad(loadOnce))
  const Section = (props: { id: string }) => createElement(resolved?.default ?? Lazy, props)
  const subscribe = (tell: () => void) => {
    waiting.add(tell)
    return () => void waiting.delete(tell)
  }
  return { Section, subscribe, ready: () => resolved !== null, layout: () => resolved?.Layout, warm: () => (resolved ? Promise.resolve(true) : warmChunk(loadOnce)) }
}

export const TAB_CHUNKS: Partial<Record<SettingsTabKey, ReturnType<typeof tabChunk>>> = {
  preferences: tabChunk(() => import('./tabs/PreferencesTabSection')),
  reading: tabChunk(() => import('./tabs/ReadingTabSection')),
  library: tabChunk(() => import('./tabs/LibraryTabSection')),
  downloads: tabChunk(() => import('./tabs/DownloadsTabSection')),
  integrations: tabChunk(() => import('./tabs/IntegrationsTabSection')),
  users: tabChunk(() => import('./tabs/UsersTabSection')),
  system: tabChunk(() => import('./tabs/SystemTabSection')),
}

const never = () => () => {}
const none = () => undefined
const yes = () => true

/** The tab's `Layout`, once its chunk is in and when it has one. Until then its cards say what is coming. */
export function useTabLayout(tab: string): TabLayout | undefined {
  const chunk = TAB_CHUNKS[tab as SettingsTabKey]
  return useSyncExternalStore(chunk?.subscribe ?? never, chunk?.layout ?? none)
}

/** Whether that is known yet. A tab without a chunk of its own always is. */
export function useTabReady(tab: string): boolean {
  const chunk = TAB_CHUNKS[tab as SettingsTabKey]
  return useSyncExternalStore(chunk?.subscribe ?? never, chunk?.ready ?? yes)
}

/** Every tab's cards, for a search over all of them. */
export function warmAllSettingsTabs(): Promise<unknown> {
  return Promise.all(Object.values(TAB_CHUNKS).map((chunk) => chunk.warm()))
}

/**
 * The route loader waits on this, so a direct link to a tab mounts its cards rather than a column of
 * placeholders. Only the tab the address names; the rest are warmed once the page is up.
 */
export function settingsTabReady(): Promise<unknown> {
  if (!window.location.pathname.endsWith('/settings')) return Promise.resolve()
  const params = new URLSearchParams(window.location.search)
  if (params.get('find')) return warmAllSettingsTabs()
  const s = params.get('s')
  const target = s ? SETTINGS_ENTRIES.find((e) => e.id === (SETTINGS_ENTRY_ALIASES[s] ?? s)) : undefined
  const tab = params.get('tab')
  const key = target?.tab ?? (tab ? (SETTINGS_TAB_ALIASES[tab] ?? tab) : null)
  return TAB_CHUNKS[key as SettingsTabKey]?.warm() ?? Promise.resolve()
}

/** Fetches the other tabs' chunks one at a time while idle, so a tab switch lands on its cards. */
export function useWarmSettingsTabs() {
  useEffect(() => {
    if (skipSpeculativeFetch()) return
    const queue = Object.values(TAB_CHUNKS)
    let cancelled = false
    let cancelIdle = () => {}
    const next = (i: number) => {
      if (cancelled || i >= queue.length) return
      cancelIdle = whenIdle(() => {
        if (!cancelled) void queue[i]!.warm().finally(() => next(i + 1))
      })
    }
    next(0)
    return () => {
      cancelled = true
      cancelIdle()
    }
  }, [])
}
