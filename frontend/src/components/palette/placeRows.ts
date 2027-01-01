import type { I18n, MessageDescriptor } from '@lingui/core'
import { msg, plural, t } from '@lingui/core/macro'
import { prepareQuery, prepareTitle } from '../../lib/fuzzySearch'
import { IconArchive, IconBell, IconSettings } from '../../lib/icons'
import { matchSettings } from '../../lib/settingsFind'
import type { NavItem } from '../../nav'
import { SETTINGS_SECTIONS, SETTINGS_TABS, settingsPath, type SettingsEntry } from '../../pages/settings/registry'
import { best, FIT, MOST_PAGES, MOST_SETTINGS, nameFit, type Fit } from './rank'
import type { Row, Section } from './rows'

type Found = { row: Row; fit: Fit }[]

/** What waits on a page, by its path. */
export type Waiting = Readonly<Record<string, { count: number } | undefined>>

function waitingLine(path: string, waiting: Waiting): string | undefined {
  const count = waiting[path]?.count ?? 0
  if (count === 0) return undefined
  if (path === '/requests') return plural(count, { one: '# request waits for you', other: '# requests wait for you' })
  if (path === '/health') return plural(count, { one: '# issue to look at', other: '# issues to look at' })
  return undefined
}

const pageRow = (path: string, title: string, icon: NavItem['icon'], section: Section, waiting: Waiting): Row => ({
  look: 'line',
  key: `page-${path}`,
  section,
  icon,
  title,
  line: waitingLine(path, waiting),
  parts: [{ id: 'open', label: title, does: 'open', press: { to: path } }],
})

/** The bell's page, which has no item in the sidebar. */
export const NOTIFICATIONS: NavItem = { label: msg`Notifications`, path: '/notifications', icon: IconBell }

export const pageRows = (items: readonly NavItem[], i18n: I18n, section: Section, waiting: Waiting): Row[] =>
  items.map((item) => pageRow(item.path, i18n._(item.label), item.icon, section, waiting))

export function findPages(navItems: readonly NavItem[], typed: string, i18n: I18n, waiting: Waiting): Found {
  const query = prepareQuery(typed)
  const rows = pageRows([...navItems, NOTIFICATIONS], i18n, null, waiting)
  // No page of the sidebar, so it only turns up when searched for, and only for whoever has the library.
  if (navItems.some((item) => item.path === '/library')) {
    rows.push(pageRow('/library/archived', t({ message: 'Archived', context: 'series' }), IconArchive, null, waiting))
  }
  return best(
    rows.flatMap((row) => {
      const fit = nameFit(query, prepareTitle(row.parts[0].label))
      return fit === null ? [] : [{ row, fit }]
    }),
    MOST_PAGES,
  )
}

/** Where a setting stands: its tab, and the section of it (or of its card) where the tab has some. */
function settingPlace(entry: SettingsEntry, visible: readonly SettingsEntry[], render: (m: MessageDescriptor) => string) {
  const tab = SETTINGS_TABS.find((candidate) => candidate.key === entry.tab)!
  const card = entry.within ? visible.find((e) => e.id === entry.within) : entry
  const section = SETTINGS_SECTIONS.find((candidate) => candidate.id === card?.section)
  return {
    icon: section?.icon ?? tab.icon,
    place: [t`Settings`, render(tab.label), section && render(section.title)].filter(Boolean).join(', '),
  }
}

/** The settings that fit, and with more than there is room for a last row that finds all of them in Settings. */
export function findSettingRows(
  visible: SettingsEntry[],
  typed: string,
  render: (m: MessageDescriptor) => string,
): { found: Found; more: Row | null } {
  const query = prepareQuery(typed)
  const all = matchSettings(visible, typed, render).map(({ entry, by }) => {
    const title = render(entry.title)
    const fit = nameFit(query, prepareTitle(title)) ?? (by === undefined ? FIT.contains : FIT.other)
    return { entry, title, by: fit === FIT.other ? by : undefined, fit }
  })
  const found = best(all, MOST_SETTINGS).map(({ entry, title, by, fit }) => {
    const { icon, place } = settingPlace(entry, visible, render)
    return {
      fit,
      row: {
        look: 'line',
        key: `setting-${entry.id}`,
        section: null,
        icon,
        title,
        line: by ? `${t`Found by “${by}”`}, ${place}` : place,
        parts: [{ id: 'open', label: title, does: 'open', press: { to: settingsPath(entry) } }],
      } satisfies Row,
    }
  })
  if (all.length <= MOST_SETTINGS) return { found, more: null }
  const title = render(msg`Find “${typed}” in Settings`)
  return {
    found,
    more: {
      look: 'line',
      key: 'find-in-settings',
      section: null,
      icon: IconSettings,
      title,
      plain: true,
      parts: [{ id: 'open', label: title, does: 'open', press: { to: `/settings?find=${encodeURIComponent(typed)}` } }],
    },
  }
}
