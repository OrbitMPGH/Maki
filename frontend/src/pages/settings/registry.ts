import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { Permission } from '../../api/auth'
import {
  IconArchive,
  IconBell,
  IconBook,
  IconBooks,
  IconDatabase,
  IconDownload,
  IconFileText,
  IconFolder,
  IconLanguage,
  IconLayoutGrid,
  IconPalette,
  IconPhoto,
  IconPlugConnected,
  IconRefresh,
  IconServer,
  IconStar,
  IconTarget,
  IconTrash,
  IconTrophy,
  IconUserCircle,
  IconUsers,
  IconWorld,
  type Icon,
} from '../../lib/icons'

/**
 * The settings page is a set of tabs, and this is the single description of what lives where.
 *
 * It exists as data rather than as JSX because two very different things read it: the page, which
 * renders a tab's entries in order, and the command palette, which searches every entry the caller
 * is allowed to see and deep-links to it. Keeping one list is what stops a card being reachable by
 * search but missing from its tab, or renamed in one place and not the other.
 *
 * `keywords` is deliberately the words a user would actually type: the labels of the controls
 * *inside* the card, not a restatement of its title. Nobody searches for "Downloads" when what they
 * want is the retry cap.
 *
 * Everything a reader sees here is a `MessageDescriptor`, not a string. This module evaluates once,
 * so a rendered string would be stuck in whichever language was active at that moment. Render at
 * the point of use, and note that any `useMemo` doing so **must** list `i18n.locale` in its
 * dependencies: without it the palette keeps matching the previous language's keywords and still
 * appears to work, which is the worst way for this to break.
 *
 * `keywords` is one message per entry holding a comma-separated list, split on render. Fifteen
 * separate messages would hand a translator fifteen disconnected words with no context; one gives
 * them the whole search vocabulary for a card at once, and lets a language add a synonym English
 * has no word for, or drop one that does not apply, without the count having to match.
 *
 * `id` is not translated. It is the anchor and the `s` deep-link parameter.
 */

export type SettingsTabKey =
  | 'account'
  | 'preferences'
  | 'reading'
  | 'library'
  | 'downloads'
  | 'integrations'
  | 'users'
  | 'system'

export interface SettingsTab {
  key: SettingsTabKey
  /** Beside its name in the list a phone shows. */
  icon: Icon
  label: MessageDescriptor
}

export interface SettingsEntry {
  /** Anchor id; also the `s` query parameter the palette deep-links with. Never translated. */
  id: string
  tab: SettingsTabKey
  /** The section of its tab, from SETTINGS_SECTIONS. On every entry without `within` of a tab that has sections. */
  section?: string
  title: MessageDescriptor
  /** A comma-separated list in one message. Split with `entryKeywords`. */
  keywords: MessageDescriptor
  /** Instance configuration: the server rejects these for a non-admin, so they are not rendered. */
  admin?: boolean
  permission?: Permission
  /**
   * Search only: a control inside another entry's card, which the palette lists by its own name.
   * The page and the jump list skip it; the control carries the `setting-{id}` anchor itself.
   */
  within?: string
  /**
   * With `within`: the control sits inside an editor or in each row of that card rather than on
   * the card itself. The New tab names it under the card instead of showing it, and a deep link
   * lands on the card.
   */
  nested?: boolean
  /**
   * The release this card or control first shipped in. Write `'next'` for unreleased work; the
   * release commit stamps the real version (`npm run settings:stamp-since -- <version>`). An entry
   * for something older names the release that brought it, so it isn't called new. Anything
   * newer than the version an instance upgraded from is listed on the New tab and gets a New pill.
   */
  since?: SettingsSince
}

export type SettingsSince = 'next' | `${number}.${number}.${number}`

export const SETTINGS_TABS: SettingsTab[] = [
  {
    key: 'account',
    icon: IconUserCircle,
    label: msg`Account`,
  },
  {
    key: 'preferences',
    icon: IconPalette,
    label: msg`Preferences`,
  },
  {
    key: 'reading',
    icon: IconBook,
    label: msg`Reading`,
  },
  {
    key: 'library',
    icon: IconBooks,
    label: msg`Library`,
  },
  {
    key: 'downloads',
    icon: IconDownload,
    label: msg`Downloads`,
  },
  {
    key: 'integrations',
    icon: IconPlugConnected,
    label: msg`Integrations`,
  },
  {
    key: 'users',
    icon: IconUsers,
    label: msg`Users & security`,
  },
  {
    key: 'system',
    icon: IconServer,
    label: msg`System`,
  },
]

export interface SettingsSectionDef {
  /** Anchor `section-{id}` and the `section` of its entries. Never translated. */
  id: string
  tab: SettingsTabKey
  title: MessageDescriptor
  icon: Icon
  /** Everything in it is kept on this device: the heading says "This device". */
  device?: boolean
}

/** Account and Users & security have none: their cards stand on their own. */
export const SETTINGS_SECTIONS: SettingsSectionDef[] = [
  { tab: 'preferences', id: 'look', title: msg`Look`, icon: IconPalette, device: true },
  { tab: 'preferences', id: 'covers', title: msg`Covers and pages`, icon: IconLayoutGrid },
  { tab: 'preferences', id: 'language', title: msg`Language and content`, icon: IconLanguage },
  { tab: 'preferences', id: 'alerts', title: msg`Notifications`, icon: IconBell },
  { tab: 'preferences', id: 'access', title: msg`Accessibility`, icon: IconUserCircle, device: true },
  { tab: 'reading', id: 'profiles', title: msg`Reader profiles`, icon: IconBook },
  { tab: 'reading', id: 'goals', title: msg`Goals and progress`, icon: IconTarget },
  { tab: 'reading', id: 'rating', title: msg`Rating and status`, icon: IconStar },
  { tab: 'reading', id: 'elsewhere', title: msg`Reading elsewhere`, icon: IconPlugConnected },
  { tab: 'library', id: 'folders', title: msg`Folders`, icon: IconFolder },
  { tab: 'library', id: 'files', title: msg`Names and files`, icon: IconFileText },
  { tab: 'library', id: 'pages', title: msg`Pages in the reader`, icon: IconPhoto },
  { tab: 'library', id: 'new-series', title: msg`New series`, icon: IconBooks },
  { tab: 'library', id: 'catalogue', title: msg`Catalogue data`, icon: IconDatabase },
  { tab: 'library', id: 'trash', title: msg`Deleted and replaced files`, icon: IconTrash },
  { tab: 'downloads', id: 'sources', title: msg`Sources`, icon: IconWorld },
  { tab: 'downloads', id: 'connections', title: msg`Connections`, icon: IconPlugConnected },
  { tab: 'downloads', id: 'queue', title: msg`Queue`, icon: IconDownload },
  { tab: 'downloads', id: 'quality', title: msg`Quality and upgrades`, icon: IconTrophy },
  { tab: 'integrations', id: 'apps', title: msg`Reading apps`, icon: IconBook },
  { tab: 'integrations', id: 'trackers', title: msg`Trackers`, icon: IconRefresh },
  { tab: 'integrations', id: 'services', title: msg`Notifications`, icon: IconBell },
  { tab: 'system', id: 'server', title: msg`This server`, icon: IconServer },
  { tab: 'system', id: 'backups', title: msg`Backup`, icon: IconArchive },
  { tab: 'system', id: 'logs', title: msg`Logs`, icon: IconFileText },
  { tab: 'system', id: 'network', title: msg`Network and storage`, icon: IconWorld },
]

export const SETTINGS_ENTRIES: SettingsEntry[] = [
  {
    id: 'sign-in',
    tab: 'account',
    title: msg`Sign-in`,
    keywords: msg({
      message: `password, change password, sessions, sign out, log out, two-factor authentication, 2fa, totp, authenticator, link single sign-on`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'api-keys',
    tab: 'account',
    title: msg`API keys`,
    keywords: msg({
      message: `api key, token`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'appearance',
    tab: 'preferences',
    section: 'look',
    title: msg`Appearance`,
    keywords: msg({
      message: `theme, dark mode, light mode, accent colour, accent color, colour, match system, auto, follow system, motion, animation, transitions, page transitions, moving covers, faster animations, speed, reduce motion`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'reduce-motion',
    tab: 'preferences',
    within: 'appearance',
    since: '0.39.0',
    title: msg`Reduce motion`,
    keywords: msg({
      message: `reduce motion, reduced motion, animation, vestibular, motion sickness, still`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'accessibility',
    tab: 'preferences',
    section: 'access',
    since: '0.39.0',
    title: msg`Accessibility`,
    keywords: msg({
      message: `accessibility, a11y, vision, low vision, colour blind, color blind, contrast, text size, font size, larger buttons, dyslexia`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'text-size',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Text size`,
    keywords: msg({
      message: `text size, font size, zoom, bigger text, larger text, magnify`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'high-contrast',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`High contrast`,
    keywords: msg({
      message: `high contrast, contrast, increase contrast, low vision, borders`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'colour-palette',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Colour-blind palette`,
    keywords: msg({
      message: `colour blind, color blind, colour blindness, deuteranopia, protanopia, tritanopia, red green, blue yellow, palette, cvd`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'larger-controls',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Larger controls`,
    keywords: msg({
      message: `larger controls, bigger buttons, touch targets, tap targets, hit area, motor`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'underline-links',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Underline links`,
    keywords: msg({
      message: `underline links, links, underline`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'reduce-transparency',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Reduce transparency`,
    keywords: msg({
      message: `transparency, translucent, opaque, solid, see-through`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'readable-font',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Readable font`,
    keywords: msg({
      message: `readable font, dyslexia, legible, atkinson hyperlegible, typeface, font`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'text-spacing',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Wider text spacing`,
    keywords: msg({
      message: `text spacing, letter spacing, word spacing, line height, dyslexia`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'notification-timing',
    tab: 'preferences',
    within: 'accessibility',
    since: '0.39.0',
    title: msg`Notification timing`,
    keywords: msg({
      message: `toast, notification timing, how long, stay, dismiss, timeout`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'series-cards',
    tab: 'preferences',
    section: 'covers',
    since: '0.38.0',
    title: msg`Reading progress on covers`,
    keywords: msg({
      message: `series cards, cards, covers, progress bar, downloads, reading progress, read ring`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'language',
    tab: 'preferences',
    section: 'language',
    title: msg`Interface language`,
    // Deliberately overlaps 'title-language' below on the bare word "language": somebody typing it
    // could mean either, and showing both cards is the answer to that rather than guessing.
    keywords: msg({
      message: `language, translation, translate, locale, interface language, ui language, english`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'title-language',
    tab: 'preferences',
    section: 'language',
    title: msg`Series titles`,
    keywords: msg({
      message: `language, title language, japanese titles, romaji, native title, original title, localised, localized`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'discover-rating',
    tab: 'preferences',
    section: 'language',
    title: msg`Content rating`,
    permission: 'ChangeContentRating',
    keywords: msg({
      message: `content rating, nsfw, erotica, mature, safe, adult`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'home-screen',
    tab: 'preferences',
    section: 'covers',
    title: msg`Start page & Home`,
    keywords: msg({
      message: `home sections, rails, continue reading, recently added, section order, edit layout, drag, reorder, hero, glance, discover layout, disable home, start page, landing page, opens on, default page`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'series-page',
    tab: 'preferences',
    section: 'covers',
    title: msg`Series page`,
    keywords: msg({
      message: `related series, more like this, similar, recommendations, rails, sequels, spin-offs`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'series-page-width',
    tab: 'preferences',
    title: msg`Full-width series page`,
    within: 'series-page',
    since: '0.38.0',
    keywords: msg({
      message: `layout, page width, gutters, margins, wide screen`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'notification-prefs',
    tab: 'preferences',
    section: 'alerts',
    title: msg`Notifications`,
    keywords: msg({
      message: `bell, inbox, alerts, toast, in-app notifications, new chapters, achievements, level up`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'related-work-notifications',
    tab: 'preferences',
    since: '0.37.0',
    title: msg`New sequels and spin-offs`,
    within: 'notification-prefs',
    nested: true,
    keywords: msg({
      message: `sequel, prequel, spin-off, side story, related works, catalogue`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'discover-weekly-notifications',
    tab: 'preferences',
    since: '0.41.0',
    title: msg`Discover Weekly is ready`,
    within: 'notification-prefs',
    nested: true,
    keywords: msg({
      message: `discover weekly, weekly picks, new series, recommendations, monday, notification`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling-gpu-notifications',
    tab: 'preferences',
    since: '0.39.0',
    title: msg`Intel GPU found for upscaling`,
    admin: true,
    within: 'notification-prefs',
    nested: true,
    keywords: msg({
      message: `gpu, graphics card, intel arc, upscaling, notification`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'push-notifications',
    tab: 'preferences',
    section: 'alerts',
    title: msg`Push to this device`,
    keywords: msg({
      message: `push, push notifications, phone notifications, desktop notifications, new chapters, notify this device`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'reader',
    tab: 'reading',
    section: 'profiles',
    title: msg`Reader profiles`,
    keywords: msg({
      message: `reading direction, right to left, rtl, ltr, webtoon, vertical, double page, page fit, tap zones, auto next chapter, reader defaults, reading profiles, profile, manga, manhwa, manhua, oel, series type, auto select, per series`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'skip-recap',
    tab: 'reading',
    since: '0.37.0',
    title: msg`Skip the recap of the previous chapter`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `recap, skip recap, previously, webtoon recap`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'hide-credit-pages',
    tab: 'reading',
    since: '0.37.0',
    title: msg`Hide credit pages`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `credits, credit pages, scanlator pages, recruitment, donation pages`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'progress-rail',
    tab: 'reading',
    since: '0.37.0',
    title: msg`Progress rail`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `progress bar, scrubber, rail, chapter progress`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'adaptive-scrolling',
    tab: 'reading',
    since: '0.39.0',
    title: msg`Adaptive scrolling`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `page up, page down, screen turns, panels, gutters`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'page-backgrounds',
    tab: 'reading',
    since: '0.37.0',
    title: msg`Background`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `page background, white, grey, gray, auto background, page colour`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'max-page-width',
    tab: 'reading',
    since: '0.39.0',
    title: msg`Max page width`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `page width, strip width, column width, webtoon width, fit width, narrow`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'tap-zone-layouts',
    tab: 'reading',
    since: '0.37.0',
    title: msg`Tap zones`,
    within: 'reader',
    nested: true,
    keywords: msg({
      message: `tap zones, tap layout, kindle, l-shape, one hand, swap tap sides`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'keyboard-shortcuts',
    tab: 'reading',
    section: 'profiles',
    since: '0.38.0',
    title: msg`Keyboard shortcuts`,
    keywords: msg({
      message: `keyboard, shortcuts, hotkeys, key bindings, keys, rebind, remap, arrow keys, page turn`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'progress',
    tab: 'reading',
    section: 'goals',
    title: msg`Progress & achievements`,
    keywords: msg({
      message: `achievement, badge, level, xp, streak, goal, leaderboard, gamification, time zone, timezone`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'rating-prompts',
    tab: 'reading',
    section: 'rating',
    title: msg`Ask how a series is going`,
    keywords: msg({
      message: `rating prompts, rating, rate, so far, provisional, score, prompt, ask, stars`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'ratings',
    tab: 'reading',
    section: 'rating',
    since: '0.38.0',
    title: msg`Scores`,
    keywords: msg({
      message: `ratings, rating, decimal, precision, breakdown, category, categories, story, art, characters, weight, score`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'reading-status',
    tab: 'reading',
    section: 'rating',
    since: '0.37.0',
    title: msg`When I stop reading a series`,
    keywords: msg({
      message: `reading status, plan to read, on hold, paused, dropped, drop, abandon, stop reading, inactive, days, automatic`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'opds',
    tab: 'reading',
    section: 'elsewhere',
    title: msg`Reading apps (OPDS)`,
    permission: 'UseOpds',
    keywords: msg({
      message: `opds catalogue, feed url, catalogue, catalog, panels, chunky, koreader, tachiyomi, mihon, streaming, token, track progress, komga, tachimanga, api key`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'koreader-sync',
    tab: 'reading',
    section: 'elsewhere',
    title: msg`KOReader sync`,
    permission: 'UseOpds',
    keywords: msg({
      message: `koreader, kosync, progress sync, sync server, offline, ereader, kobo, kindle, read progress`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'offline-reading',
    tab: 'reading',
    section: 'elsewhere',
    title: msg`Offline on this device`,
    keywords: msg({
      message: `offline reading, offline, save for offline, download to device, read offline, storage, install app, home screen, pwa`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'kavita-sync',
    tab: 'reading',
    section: 'elsewhere',
    title: msg`Kavita read status`,
    keywords: msg({
      message: `kavita read sync, mark read in kavita, push to kavita, import read status, kavita progress, live sync, instant`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'root-folders',
    tab: 'library',
    section: 'folders',
    title: msg`Root folders`,
    admin: true,
    keywords: msg({
      message: `library path, storage, disk, free space, folder`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'low-disk-hold',
    tab: 'library',
    since: '0.37.0',
    title: msg`Free space to keep`,
    admin: true,
    within: 'root-folders',
    nested: true,
    keywords: msg({
      message: `low disk, disk space, free space, drive full, pause downloads`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'root-folder-rules',
    tab: 'library',
    section: 'folders',
    since: '0.37.0',
    title: msg`Where new series go`,
    admin: true,
    keywords: msg({
      message: `root folder rules, rules, routing, default folder, webtoon folder, adult folder, manhwa, manhua, content rating`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'naming',
    tab: 'library',
    section: 'files',
    title: msg`Naming`,
    admin: true,
    keywords: msg({
      message: `folder naming, rename folder, rename files, imported files, chapter format, chapter title format, series folder format, naming tokens, file name, rename all`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'chapter-title-format',
    tab: 'library',
    within: 'naming',
    since: '0.40.0',
    admin: true,
    title: msg`Chapter title format`,
    keywords: msg({
      message: `chapter title, display title, chapter title format, komga, opds, comicinfo, template, release group`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'name-parsing',
    tab: 'library',
    section: 'folders',
    title: msg`File name parsing`,
    admin: true,
    keywords: msg({
      message: `file name parsing, volume marker, chapter marker, tome, band, release names, unrecognized files, french, german, spanish, japanese, korean, chinese`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'drop-folder',
    tab: 'library',
    section: 'folders',
    since: '0.37.0',
    title: msg`Drop folder`,
    admin: true,
    keywords: msg({
      message: `drop folder, watch folder, auto import, incoming, blackhole, move, copy, poll`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'library-files',
    tab: 'library',
    section: 'files',
    title: msg`ComicInfo & covers`,
    admin: true,
    keywords: msg({
      message: `comicinfo, comicinfo.xml, cover.jpg, folder poster, library files, komga`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'page-conversion',
    tab: 'library',
    section: 'files',
    title: msg`Page conversion`,
    admin: true,
    keywords: msg({
      message: `page conversion, webp, avif, convert pages, compress, disk space, file size, re-encode, image format, quality, stops, lossless, compare, preview, before and after, wizard`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling',
    tab: 'library',
    section: 'pages',
    title: msg`Server upscaling`,
    admin: true,
    keywords: msg({
      message: `upscale, upscaling, enhance, sharpen, model, onnx, real-esrgan, span, cpu threads, page cache`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'prepare-ahead',
    tab: 'library',
    since: '0.37.0',
    title: msg`Prepare chapters ahead`,
    admin: true,
    within: 'upscaling',
    keywords: msg({
      message: `prepare ahead, pre-upscale, next chapter, background upscaling, warm up`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling-jpeg-xl',
    tab: 'library',
    since: '0.37.0',
    title: msg`JPEG XL for colour pages`,
    admin: true,
    within: 'upscaling',
    keywords: msg({
      message: `jpeg xl, jxl, colour pages, color pages, banding, gradients, webp`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling-setup',
    tab: 'library',
    since: '0.39.0',
    title: msg`Upscaling setup`,
    admin: true,
    within: 'upscaling',
    keywords: msg({
      message: `setup, wizard, gpu, cpu, measure, benchmark, openvino, upscaling speed`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling-device',
    tab: 'library',
    since: '0.39.0',
    title: msg`Upscaling device`,
    admin: true,
    within: 'upscaling',
    keywords: msg({
      message: `gpu, graphics card, intel arc, openvino, hardware acceleration, device, upscaling speed`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling-cpu-engine',
    tab: 'library',
    since: '0.39.0',
    title: msg`CPU engine for upscaling`,
    admin: true,
    within: 'upscaling',
    keywords: msg({
      message: `openvino, onnx runtime, cpu engine, upscaling speed, calibration`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upscaling-maki-2x-pro',
    tab: 'library',
    since: '0.42.0',
    title: msg`Maki 2x Pro`,
    admin: true,
    within: 'upscaling',
    nested: true,
    keywords: msg({
      message: `maki 2x pro, pro model, upscaling model, sharper, colour, color, black and white, manga, webtoon`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'credit-scan',
    tab: 'library',
    section: 'pages',
    since: '0.37.0',
    title: msg`Credit pages`,
    admin: true,
    keywords: msg({
      message: `credit pages, hide credits, scanlator, credits, ads, recruitment, background scan, ocr, release groups, scanlation group`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'watermarks',
    tab: 'library',
    section: 'pages',
    since: '0.39.0',
    title: msg`Watermarks`,
    admin: true,
    keywords: msg({
      message: `watermark, watermarks, logo, aggregator, scanlation site, stamp, remove watermark`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'recycle-bin',
    tab: 'library',
    section: 'trash',
    title: msg`Recycle bin`,
    permission: 'DeleteSeries',
    keywords: msg({
      message: `recycle bin, trash, deleted files, restore, undelete, empty bin, retention`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'auto-tag-rules',
    tab: 'library',
    section: 'new-series',
    since: '0.37.0',
    title: msg`Auto-tag rules`,
    permission: 'ManageTags',
    keywords: msg({
      message: `auto tag, automatic tags, tag rules, rules, tag new series, collections, labels`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'monitoring',
    tab: 'library',
    section: 'new-series',
    title: msg`New series defaults`,
    admin: true,
    keywords: msg({
      message: `specials, omake, decimal chapters, monitor new items, monitoring, incognito, no scrobble, content rating, add series`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'skip-chapter-zero',
    tab: 'library',
    within: 'monitoring',
    since: '0.39.0',
    admin: true,
    title: msg`Skip chapter 0`,
    keywords: msg({
      message: `chapter 0, chapter zero, prologue, prequel, teaser, wanted, monitoring`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'metadata',
    tab: 'library',
    section: 'catalogue',
    title: msg`Metadata database`,
    admin: true,
    keywords: msg({
      message: `mangabaka, local database, dump, snapshot, refresh metadata`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'recommendations',
    tab: 'library',
    section: 'catalogue',
    title: msg`Semantic search & recommendations`,
    admin: true,
    keywords: msg({
      message: `embeddings, embedding model, semantic search, vectors, discover search`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'downloads',
    tab: 'downloads',
    section: 'queue',
    title: msg`Download queue`,
    admin: true,
    keywords: msg({
      message: `concurrent, workers, retry, max attempts, backoff`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'stray-chapters',
    tab: 'downloads',
    since: '0.42.0',
    title: msg`Stray chapter limit`,
    admin: true,
    within: 'downloads',
    keywords: msg({
      message: `stray chapter, wrong chapter number, fake chapter, chapter 9000, total chapters, chapter gap`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'smart-download',
    tab: 'downloads',
    title: msg`Smart download`,
    admin: true,
    within: 'downloads',
    keywords: msg({
      message: `smart download, unread trigger`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'read-cleanup',
    tab: 'downloads',
    section: 'queue',
    title: msg`Clean up read chapters`,
    admin: true,
    keywords: msg({
      message: `delete read, auto delete, cleanup, clean up, disk space, retention, remove read chapters`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'languages',
    tab: 'downloads',
    section: 'sources',
    title: msg`Languages`,
    admin: true,
    keywords: msg({
      message: `language, languages, download language, language priority, preferred language`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'sources',
    tab: 'downloads',
    section: 'sources',
    title: msg`Sources`,
    admin: true,
    keywords: msg({
      message: `scrapers, manage sources, priority, source priority, source order, best quality, 18+, adult sources, mangadex, mangafire, webtoons, asura, tcb, flame comics, order sources, disable source, auto-match, reorder, dynasty scans, dynasty, yuri, mangalib, toonily, manhwa, gigaviewer, jump+, shonen jump plus, comic days, sunday webry, magcomi, tonari no young jump, zenon, kurage bunch, manhwa18, manhwa18.net, manhwa18net, manhwaweb, manhwa web, manhwaweb.com, shinigami, shngm, olympus, olympus scanlation, olympusxyz, subo de nivel solo, animesama, anime-sama, anime sama, naver, naver webtoon, 네이버 웹툰, manga-tube, mangatube, manga tube, manhuagui, 漫画柜, mhgui, cuutruyen, cứu truyện, cuu truyen, mangaworld, manga world, comic walker, comicwalker, kadocomi, kadokawa, rawkuma, raw, raw manga, ラークマ, mangadenizi, manga denizi, teamx, team-x, team x, olympustaff, taiyo, taiyo.moe, madokami, custom source, add site, set up a site, scanlator, website, definition, import definition`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'volume-first',
    tab: 'downloads',
    since: '0.37.0',
    title: msg`Look for volume releases first`,
    admin: true,
    within: 'sources',
    keywords: msg({
      message: `volume first, volume release, new series, torrent, indexer, hold sources`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'volume-substitution',
    tab: 'downloads',
    since: '0.42.0',
    title: msg`Download a volume instead of its chapters`,
    admin: true,
    within: 'sources',
    keywords: msg({
      message: `volume, whole volume, next chapters, smart download, madokami, better quality`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'source-discovery',
    tab: 'downloads',
    since: '0.42.0',
    title: msg`Look for new sources`,
    admin: true,
    within: 'sources',
    keywords: msg({
      message: `new sources, find sources, discover sources, rematch, re-match, auto-match, background search`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'flaresolverr',
    tab: 'downloads',
    section: 'connections',
    title: msg`FlareSolverr`,
    admin: true,
    keywords: msg({
      message: `cloudflare, challenge, proxy, 8191`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'madokami',
    tab: 'downloads',
    section: 'connections',
    since: '0.42.0',
    title: msg`Madokami`,
    admin: true,
    keywords: msg({
      message: `madokami, login, account, username, password, source login`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'source-proxy',
    tab: 'downloads',
    section: 'connections',
    since: '0.38.0',
    title: msg`Source proxy`,
    admin: true,
    keywords: msg({
      message: `proxy, vpn, blocked, ip, http proxy, access denied`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'indexer',
    tab: 'downloads',
    section: 'connections',
    title: msg`Indexer`,
    admin: true,
    keywords: msg({
      message: `indexer, prowlarr, jackett, torrent search, api key, releases, indexers, torznab, categories`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'downloadclient',
    tab: 'downloads',
    section: 'connections',
    title: msg`Download client`,
    admin: true,
    keywords: msg({
      message: `download client, torrent client, qBittorrent, Transmission, Deluge, label, category, path mapping, seeding, seed ratio, stalled, declined releases`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'remove-after-seeding',
    tab: 'downloads',
    since: '0.37.0',
    title: msg`Remove torrents after seeding`,
    admin: true,
    within: 'downloadclient',
    keywords: msg({
      message: `seed ratio, seeding time, after seeding, remove torrent, cleanup`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'stalled-torrents',
    tab: 'downloads',
    since: '0.37.0',
    title: msg`Stalled torrents`,
    admin: true,
    within: 'downloadclient',
    keywords: msg({
      message: `stalled, stuck, no peers, no seeds, dead torrent, timeout`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'profiles',
    tab: 'downloads',
    section: 'quality',
    title: msg`Quality profiles`,
    admin: true,
    keywords: msg({
      message: `upgrade profile, quality profile, cutoff, tier, aggregator, scanlator, official, volume, upgrade until score, page tolerance, minimum score gain, maximum score loss, allow replacing unknown, resolution weight, compression weight, measured quality`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'formats',
    tab: 'downloads',
    section: 'quality',
    title: msg`Quality formats`,
    admin: true,
    keywords: msg({
      message: `quality format, condition, high resolution, format score, regex, group matches, release name matches, image format, minimum width`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upgrades',
    tab: 'downloads',
    section: 'quality',
    title: msg`Upgrade scan`,
    admin: true,
    keywords: msg({
      message: `upgrade, quality profile, default profile, automatic upgrades`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'upgrade-unread-only',
    tab: 'downloads',
    since: '0.39.0',
    title: msg`Skip read chapters in upgrades`,
    admin: true,
    within: 'upgrades',
    keywords: msg({
      message: `read, unread, finished, skip read chapters, upgrade only unread`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'volume-releases',
    tab: 'downloads',
    section: 'quality',
    title: msg`Volume releases`,
    admin: true,
    keywords: msg({
      message: `volume, volume packs, volume search, auto-grab, proposals, torrent, missing chapters, licensed, seeders, minimum seeders`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'missing-chapter-search',
    tab: 'downloads',
    since: '0.37.0',
    title: msg`Search releases for chapters no source has`,
    admin: true,
    within: 'volume-releases',
    keywords: msg({
      message: `licensed, delisted, taken down, missing chapters, no source, torrent search`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'minimum-seeders',
    tab: 'downloads',
    since: '0.37.0',
    title: msg`Minimum seeders`,
    admin: true,
    within: 'volume-releases',
    keywords: msg({
      message: `seeders, seeds, peers, dead torrent`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'auto-approve-volumes',
    tab: 'downloads',
    since: '0.37.0',
    title: msg`Approve volume releases automatically`,
    admin: true,
    within: 'volume-releases',
    keywords: msg({
      message: `auto approve, automatic approval, proposals, size ceiling, volume packs`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'kavita',
    tab: 'integrations',
    section: 'apps',
    title: msg`Kavita`,
    admin: true,
    keywords: msg({
      message: `scan, api key, path mapping, covers, library server, attribute reading, kavita user, progress owner, kavita libraries`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'suwayomi',
    tab: 'integrations',
    section: 'apps',
    title: msg`Suwayomi`,
    admin: true,
    keywords: msg({
      message: `suwayomi, tachidesk, mihon, tachiyomi, extensions, extension sources, more sources, graphql, 4567`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'scrobbling',
    tab: 'integrations',
    section: 'trackers',
    title: msg`Trackers`,
    permission: 'UseTrackers',
    keywords: msg({
      message: `anilist, myanimelist, mal, mangabaka, kitsu, mangaupdates, mu, trackers, oauth, client id, client secret, sync interval, plan to read`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'tracker-import-progress',
    tab: 'integrations',
    since: '0.42.0',
    title: msg`Import reading progress`,
    permission: 'UseTrackers',
    within: 'scrobbling',
    nested: true,
    keywords: msg({
      message: `import progress, mark read, read elsewhere, two-way sync, pull progress, anilist, tracker progress`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'tracker-manga-list',
    tab: 'integrations',
    since: '0.42.0',
    title: msg`Use manga list for recommendations`,
    permission: 'UseTrackers',
    within: 'scrobbling',
    nested: true,
    keywords: msg({
      message: `manga list, already read, read elsewhere, recommendations, taste, tracker list, stop recommending`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'import-lists',
    tab: 'integrations',
    section: 'trackers',
    title: msg`Import lists`,
    permission: 'UseTrackers',
    keywords: msg({
      message: `import list, anilist, mal, kitsu, mangaupdates, mu, tracker, auto add`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'notifications',
    tab: 'integrations',
    section: 'services',
    title: msg`Notification connections`,
    admin: true,
    keywords: msg({
      message: `discord, webhook, telegram, notifiarr, ntfy, gotify, pushover, apprise, slack, mattermost, alerts, events, notifications, outbound, tags, requests, series added, series removed, manual match`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'users',
    tab: 'users',
    title: msg`Users`,
    admin: true,
    keywords: msg({
      message: `accounts, permissions, disable user, add user, admin`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'user-mode',
    tab: 'users',
    title: msg`Single-user mode`,
    admin: true,
    within: 'users',
    keywords: msg({
      message: `requests, request, single user, multi user, multi-user, household, family, sharing, leaderboard, reader picker`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'login-names',
    tab: 'users',
    title: msg`Show login names to everyone`,
    admin: true,
    within: 'users',
    keywords: msg({
      message: `username, login name, display name, another reader, privacy, names`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'security',
    tab: 'users',
    title: msg`Sign-in policy`,
    admin: true,
    keywords: msg({
      message: `lockout, failed attempts, session lifetime`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'signin-page',
    tab: 'users',
    title: msg`Sign-in page`,
    admin: true,
    keywords: msg({
      message: `login page, background, covers, mosaic, wallpaper`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'oidc',
    tab: 'users',
    title: msg`Single sign-on`,
    admin: true,
    keywords: msg({
      message: `oidc, openid connect, sso, authelia, authentik, keycloak, issuer, client id, auto provision`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },

  {
    id: 'network',
    tab: 'system',
    section: 'network',
    title: msg`Network`,
    admin: true,
    keywords: msg({
      message: `https, require https, trusted proxies, hsts, other devices, lan, localhost, firewall, phone`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'backup',
    tab: 'system',
    section: 'backups',
    title: msg`Backup & restore`,
    admin: true,
    keywords: msg({
      message: `backup, restore, zip, retention, database, export`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'image-cache',
    tab: 'system',
    section: 'network',
    title: msg`Image cache`,
    admin: true,
    keywords: msg({
      message: `covers, posters, artwork, thumbnails, rebuild image cache, missing covers, broken cover, clear cache, mediacover`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'health',
    tab: 'system',
    section: 'network',
    title: msg`Library health`,
    admin: true,
    keywords: msg({
      message: `health, scan, verify, reconciliation, scan hour, timezone, low disk, disk space, threshold, stale backup`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'logs',
    tab: 'system',
    section: 'logs',
    title: msg`Logs`,
    admin: true,
    since: '0.39.0',
    keywords: msg({
      message: `logs, log viewer, log level, debug, errors, warnings, rotation, log files, access log, crowdsec, fail2ban, download logs`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'updates',
    tab: 'system',
    section: 'server',
    title: msg`Updates`,
    admin: true,
    keywords: msg({
      message: `new version, check for updates, release, github`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
  {
    id: 'setup-guide',
    tab: 'system',
    section: 'server',
    title: msg`Setup guide`,
    admin: true,
    since: '0.16.0',
    keywords: msg({
      message: `setup wizard, first run, welcome, start over, onboarding`,
      comment: `Search terms for the settings command palette, not prose. Translate each term as the word someone would actually type in this language, keep them comma-separated, and add or drop terms freely: the list does not have to match English item for item.`,
    }),
  },
]

/** Old `s` ids that were renamed or split, so bookmarks and stored links still land on a card. */
export const SETTINGS_ENTRY_ALIASES: Record<string, string> = {
  account: 'sign-in',
  'source-languages': 'languages',
  backups: 'backup',
  prowlarr: 'indexer',
  qbittorrent: 'downloadclient',
}

/** Old `tab` values. `connections` is still emitted by stored health notifications. */
export const SETTINGS_TAB_ALIASES: Record<string, string> = {
  connections: 'downloads',
}

/** True when the signed-in caller may see this card at all. */
export function entryVisible(
  entry: SettingsEntry,
  isAdmin: boolean,
  can: (permission: Permission) => boolean,
): boolean {
  if (entry.admin && !isAdmin) return false
  if (entry.permission && !can(entry.permission)) return false
  return true
}

/** The card's search vocabulary, as written for the active language. */
export function entryKeywords(entry: SettingsEntry, render: (m: MessageDescriptor) => string): string[] {
  return render(entry.keywords)
    .split(',')
    .map((k) => k.trim().toLowerCase())
    .filter(Boolean)
}

/**
 * For the command palette (Settings itself uses `findSettings`). Substring match over the title, the
 * tab's own label and the keyword list, so "rtl", "cloudflare" and "reading" all land somewhere
 * sensible. Deliberately not fuzzy: a settings list this small gets noisier from fuzziness, not more useful.
 *
 * Takes a renderer rather than reading the descriptors itself, because it is a plain function and
 * cannot call a hook. Pass `_` from `useLingui()`, and key the caller's memo on `i18n.locale`.
 */
export function matchesSettingsQuery(
  entry: SettingsEntry,
  query: string,
  render: (m: MessageDescriptor) => string,
): boolean {
  const q = query.trim().toLowerCase()
  if (!q) return false
  if (render(entry.title).toLowerCase().includes(q)) return true
  if (entryKeywords(entry, render).some((k) => k.includes(q))) return true
  const tab = SETTINGS_TABS.find((candidate) => candidate.key === entry.tab)
  return tab ? render(tab.label).toLowerCase().includes(q) : false
}

/** Deep link the command palette hands to the router. */
export function settingsPath(entry: SettingsEntry): string {
  return `/settings?tab=${entry.tab}&s=${entry.id}`
}

/** What a tab is made of: its sections, or its cards where they stand on their own (Account, Users & security). */
export function tabParts(visible: SettingsEntry[], tab: string): { sections: SettingsSectionDef[]; cards: SettingsEntry[] } {
  return {
    sections: SETTINGS_SECTIONS.filter((s) => s.tab === tab && visible.some((e) => e.section === s.id)),
    cards: visible.filter((e) => e.tab === tab && !e.within),
  }
}
