import type { MetadataSettings, UiSettings } from '../api/hooks'

const START_ROUTE_KEY = 'maki-start-route'
export type StartPageTarget = '/home' | '/library' | '/discover'

export function resolveStartPageTarget(ui: Pick<UiSettings, 'startPage' | 'homeLayout'> | undefined, discoverAvailable: boolean): StartPageTarget {
  const homeEnabled = ui?.homeLayout?.enabled ?? true
  if (ui?.startPage === 'discover' && discoverAvailable) return '/discover'
  if (ui?.startPage === 'library') return '/library'
  return homeEnabled ? '/home' : '/library'
}

export function isDiscoverAvailable(meta: Pick<MetadataSettings, 'dumpPresent'> | undefined): boolean { return Boolean(meta?.dumpPresent) }

export function rememberStartPageTarget(target: StartPageTarget): void { try { localStorage.setItem(START_ROUTE_KEY, target) } catch { } }
