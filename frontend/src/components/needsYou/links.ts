import type { MessageDescriptor } from '@lingui/core'
import { msg } from '@lingui/core/macro'

/** Settings cards something stuck can lead to, by the `s` in their address. */
const CARDS: Record<string, MessageDescriptor> = {
  flaresolverr: msg`Open FlareSolverr settings`,
  'source-proxy': msg`Open proxy settings`,
  downloadclient: msg`Open client settings`,
  indexer: msg`Open indexer settings`,
  sources: msg`Open source settings`,
  madokami: msg`Open Madokami settings`,
  'root-folders': msg`Open folder settings`,
  'drop-folder': msg`Open drop folder settings`,
  'recycle-bin': msg`Open recycle bin settings`,
  upscaling: msg`Open upscaling settings`,
  metadata: msg`Open metadata settings`,
  kavita: msg`Open Kavita settings`,
  suwayomi: msg`Open Suwayomi settings`,
  scrobbling: msg`Open tracker settings`,
  notifications: msg`Open notification settings`,
  'import-lists': msg`Open import list settings`,
  backup: msg`Open backup settings`,
  updates: msg`Open update settings`,
  health: msg`Open health settings`,
}

const HEALTH_TABS: Record<string, MessageDescriptor> = {
  files: msg`Show the files`,
  repairs: msg`Show the repairs`,
  history: msg`Show health history`,
}

const PAGES: Record<string, MessageDescriptor> = {
  '/settings': msg`Open settings`,
  '/health': msg`Go to Health`,
  '/activity': msg`Go to Activity`,
  '/import': msg`Go to Import`,
  '/requests': msg`Go to Requests`,
  '/scrobble': msg`Go to Scrobble`,
}

const pick = (from: Record<string, MessageDescriptor>, key: string | null) =>
  key !== null && Object.hasOwn(from, key) ? from[key] : undefined

/** Names a button after the place it opens. */
export function linkLabel(path: string): MessageDescriptor {
  // Only read, never followed, so where the base points makes no difference.
  const { pathname, searchParams, hash } = new URL(path, 'http://maki')
  const tab = searchParams.get('tab')
  if (pathname.startsWith('/series/')) return msg`Open series`
  if (pathname === '/activity' && hash === '#queue') return msg`Show in queue`
  if (pathname === '/activity' && tab === 'upgrades') return msg`Show upgrades`
  return (
    (pathname === '/settings' ? pick(CARDS, searchParams.get('s')) : undefined) ??
    (pathname === '/health' ? pick(HEALTH_TABS, tab) : undefined) ??
    pick(PAGES, pathname) ??
    msg`Show where`
  )
}
