import { expect, it } from 'vitest'
import { SETTINGS_ENTRIES, SETTINGS_SECTIONS, type SettingsTabKey } from './registry'

/** Links in notifications, bookmarks and docs carry these. Add to the list; take nothing out. */
const IDS = `
sign-in api-keys appearance reduce-motion accessibility text-size high-contrast colour-palette larger-controls
underline-links reduce-transparency readable-font text-spacing notification-timing series-cards language
title-language discover-rating home-screen series-page series-page-width notification-prefs related-work-notifications
discover-weekly-notifications rewind-notifications upscaling-gpu-notifications push-notifications reader skip-recap hide-credit-pages
progress-rail adaptive-scrolling page-backgrounds max-page-width tap-zone-layouts keyboard-shortcuts progress
rating-prompts ratings reading-status opds koreader-sync offline-reading kavita-sync root-folders low-disk-hold
root-folder-rules naming chapter-title-format name-parsing drop-folder library-files page-conversion upscaling
prepare-ahead upscaling-jpeg-xl upscaling-setup upscaling-device upscaling-cpu-engine upscaling-maki-2x-pro
credit-scan watermarks recycle-bin auto-tag-rules monitoring skip-chapter-zero metadata recommendations downloads
stray-chapters smart-download read-cleanup languages sources volume-first volume-substitution source-discovery
flaresolverr madokami source-proxy indexer downloadclient remove-after-seeding stalled-torrents profiles formats
upgrades upgrade-unread-only volume-releases missing-chapter-search minimum-seeders auto-approve-volumes kavita
suwayomi scrobbling tracker-import-progress tracker-manga-list import-lists notifications users user-mode login-names
security signin-page oidc network backup image-cache health logs updates setup-guide
`
  .trim()
  .split(/\s+/)

const IN_SECTIONS: SettingsTabKey[] = ['preferences', 'reading', 'library', 'downloads', 'integrations', 'system']

it('keeps the id of every setting', () => {
  const ids = SETTINGS_ENTRIES.map((e) => e.id)
  expect(new Set(ids).size).toBe(ids.length)
  expect(IDS.filter((id) => !ids.includes(id))).toEqual([])
  expect(ids.filter((id) => !IDS.includes(id))).toEqual([])
})

it('gives each card of the six tabs one section of its own tab', () => {
  for (const entry of SETTINGS_ENTRIES) {
    const section = SETTINGS_SECTIONS.find((s) => s.id === entry.section)
    if (entry.within || !IN_SECTIONS.includes(entry.tab)) expect(entry.section, entry.id).toBeUndefined()
    else expect(section?.tab, entry.id).toBe(entry.tab)
  }
})

it('has no section without a card, and none twice', () => {
  const ids = SETTINGS_SECTIONS.map((s) => s.id)
  expect(new Set(ids).size).toBe(ids.length)
  expect(ids.filter((id) => !SETTINGS_ENTRIES.some((e) => e.section === id))).toEqual([])
})
