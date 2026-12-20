import {
  IconActivity, IconFolderDown, IconHistory, IconHeartbeat, IconHome, IconInbox, IconLibrary, IconPlus, IconRefreshDot, IconSettings,
  IconCompass, type Icon,
} from './lib/icons'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'

export interface NavItem { label: MessageDescriptor; path: string; icon: Icon; end?: boolean; within?: string[] }
export const NAV_SECTIONS: { label: MessageDescriptor; items: NavItem[] }[] = [
  {
    label: msg`Collection`,
    items: [
      // needs `end` any more, since nothing here prefix-matches anything else.
      { label: msg`Home`, path: '/home', icon: IconHome },
      { label: msg`Library`, path: '/library', icon: IconLibrary, within: ['/series/'] },
      { label: msg`Add series`, path: '/add', icon: IconPlus },
      { label: msg`Discover`, path: '/discover', icon: IconCompass, within: ['/creator/'] },
      { label: msg`Import`, path: '/import', icon: IconFolderDown },
      { label: msg`Stats`, path: '/stats', icon: IconHistory },
    ],
  },
  {
    label: msg`Automation`,
    items: [
      { label: msg`Activity`, path: '/activity', icon: IconActivity }, { label: msg`Requests`, path: '/requests', icon: IconInbox },
      { label: msg`Scrobble`, path: '/scrobble', icon: IconRefreshDot },
    ],
  },
  { label: msg`System`, items: [{ label: msg`Health`, path: '/health', icon: IconHeartbeat }, { label: msg`Settings`, path: '/settings', icon: IconSettings }], },
]
export const ALL_ITEMS = NAV_SECTIONS.flatMap((s) => s.items)
export interface NavAvailability {
  isAdmin?: boolean; discoverAvailable: boolean; homeEnabled: boolean; canAdd: boolean; canImport: boolean; canTrack: boolean;
  requestsVisible: boolean;
}

export function navSections({ discoverAvailable, homeEnabled, canAdd, canImport, canTrack, requestsVisible, isAdmin = false }: NavAvailability): typeof NAV_SECTIONS {
  const hidden = new Set<string>()
  if (!isAdmin) hidden.add('/health')
  if (!discoverAvailable) hidden.add('/discover')
  if (!homeEnabled) hidden.add('/home')
  if (!requestsVisible) hidden.add('/requests')
  if (!canImport) hidden.add('/import')
  if (!canTrack) hidden.add('/scrobble')
  return NAV_SECTIONS.map((section) => ({
    ...section, items: section.items .filter((item) => !hidden.has(item.path)) .map((item) => item.path === '/add' && !canAdd ? { ...item, label: msg`Request series` } : item,),
  }))
}

export function isActive(item: NavItem, pathname: string): boolean { return item.end ? pathname === item.path : pathname.startsWith(item.path) }

export function isInSection(item: NavItem, pathname: string): boolean { return isActive(item, pathname) || (item.within?.some((p) => pathname.startsWith(p)) ?? false) }

export function pageTitle(pathname: string): MessageDescriptor | null {
  if (pathname.startsWith('/series/')) return msg`Series`
  if (pathname.startsWith('/notifications')) return msg`Notifications`
  return ALL_ITEMS.find((i) => isActive(i, pathname))?.label ?? null
}
