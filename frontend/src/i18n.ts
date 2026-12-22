import { i18n } from '@lingui/core'

/**
 * The languages Maki ships a translation for. Unlike `ui.titlelanguage`, which accepts any code a
 * metadata provider might tag a title with, this is a closed set: a code with no catalogue behind it
 * would render every string as its internal message id.
 *
 * Labels are endonyms and are never translated. A picker that writes "Tyska" for a Swede and
 * "German" for everyone else is harder to use than one that always writes "Deutsch".
 */
export const SUPPORTED_LOCALES = [
  { code: 'en', label: 'English' },
  { code: 'de', label: 'Deutsch' },
  { code: 'fr', label: 'Français' },
  { code: 'es', label: 'Español' },
  { code: 'pt-BR', label: 'Português (Brasil)' },
  { code: 'pl', label: 'Polski' },
  { code: 'ru', label: 'Русский' },
  { code: 'tr', label: 'Türkçe' },
  { code: 'ja', label: '日本語' },
  { code: 'zh-Hans', label: '简体中文' },
  { code: 'ko', label: '한국어' },
] as const

export type LocaleCode = (typeof SUPPORTED_LOCALES)[number]['code']

export const DEFAULT_LOCALE: LocaleCode = 'en'

/** Read before first paint, so the app never renders a frame in the wrong language. */
const STORAGE_KEY = 'maki-language'

const CODES = SUPPORTED_LOCALES.map((l) => l.code) as readonly string[]

/**
 * The nearest shipped locale to `tag`, or null. Matches exactly first, then on the primary subtag,
 * so a browser asking for `de-AT` or `fr-CA` gets German or French rather than English. `pt-BR` is
 * deliberately the only Portuguese: `pt` resolves to it because a Brazilian UI reads far better to a
 * European Portuguese speaker than an English one does.
 */
export function matchLocale(tag: string | null | undefined): LocaleCode | null {
  if (!tag) return null
  const wanted = tag.trim()
  if (!wanted) return null

  const exact = CODES.find((c) => c.toLowerCase() === wanted.toLowerCase())
  if (exact) return exact as LocaleCode

  const primary = wanted.split('-')[0].toLowerCase()
  const byPrimary = CODES.find((c) => c.split('-')[0].toLowerCase() === primary)
  return (byPrimary as LocaleCode) ?? null
}

/** The stored choice, or null when the user has never picked one. */
export function storedLocale(): LocaleCode | null {
  try {
    return matchLocale(localStorage.getItem(STORAGE_KEY))
  } catch {
    // Private mode, or site data blocked. Fall through to the browser's own preference.
    return null
  }
}

export function storeLocale(locale: LocaleCode): void {
  try {
    localStorage.setItem(STORAGE_KEY, locale)
  } catch {
    // Not being able to remember the choice is not a reason to refuse to make it.
  }
}

/**
 * Forgets the stored choice, so the next resolve falls through to the browser.
 *
 * Choosing "Automatic" clears the server value, and `useLanguageSync` ignores a blank server value
 * on purpose. That leaves this as the only thing still naming a language, and it would win on every
 * load: the setting would read Automatic while the app stayed in whatever was picked last.
 */
export function clearStoredLocale(): void {
  try {
    localStorage.removeItem(STORAGE_KEY)
  } catch {
    // Same as storing: not being able to forget is not a reason to refuse the choice.
  }
}

/** The best shipped match for the browser's own preference, ignoring any stored choice. */
export function browserLocale(): LocaleCode {
  for (const tag of navigator.languages ?? [navigator.language]) {
    const match = matchLocale(tag)
    if (match) return match
  }
  return DEFAULT_LOCALE
}

/**
 * What to activate before the first render: the stored choice, else the best match against the
 * browser's own list, else English. The server's `ui.language` is authoritative once it loads and
 * `LanguageSync` adopts it, but waiting for that round trip would mean a flash of English.
 */
export function resolveInitialLocale(): LocaleCode {
  return storedLocale() ?? browserLocale()
}

type CatalogModule = Promise<{ messages: Record<string, string> }>
type LocaleLoaderMap = Record<LocaleCode, () => CatalogModule>

export type CatalogGroup =
  | 'settings'
  | 'stats'
  | 'health'
  | 'ops'
  | 'discover'
  | 'glossary'
  | 'series'
  | 'reader'
  | 'activity'
  | 'setup'

const ALL_GROUPS: readonly CatalogGroup[] = [
  'settings',
  'stats',
  'health',
  'ops',
  'discover',
  'glossary',
  'series',
  'reader',
  'activity',
  'setup',
]

// Static literal specifiers, one per shipped locale, through the `@locales` alias (`vite.config.ts`)
// rather than a relative `../../locales/...` traversal so Linux/musl Docker builds resolve cleanly.
const CORE_LOADERS: LocaleLoaderMap = {
  en: () => import('@locales/en/client.po'),
  de: () => import('@locales/de/client.po'),
  fr: () => import('@locales/fr/client.po'),
  es: () => import('@locales/es/client.po'),
  'pt-BR': () => import('@locales/pt-BR/client.po'),
  pl: () => import('@locales/pl/client.po'),
  ru: () => import('@locales/ru/client.po'),
  tr: () => import('@locales/tr/client.po'),
  ja: () => import('@locales/ja/client.po'),
  'zh-Hans': () => import('@locales/zh-Hans/client.po'),
  ko: () => import('@locales/ko/client.po'),
}

const GROUP_LOADERS: Record<CatalogGroup, LocaleLoaderMap> = {
  settings: {
    en: () => import('@locales/en/client.po?slice=settings'),
    de: () => import('@locales/de/client.po?slice=settings'),
    fr: () => import('@locales/fr/client.po?slice=settings'),
    es: () => import('@locales/es/client.po?slice=settings'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=settings'),
    pl: () => import('@locales/pl/client.po?slice=settings'),
    ru: () => import('@locales/ru/client.po?slice=settings'),
    tr: () => import('@locales/tr/client.po?slice=settings'),
    ja: () => import('@locales/ja/client.po?slice=settings'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=settings'),
    ko: () => import('@locales/ko/client.po?slice=settings'),
  },
  stats: {
    en: () => import('@locales/en/client.po?slice=stats'),
    de: () => import('@locales/de/client.po?slice=stats'),
    fr: () => import('@locales/fr/client.po?slice=stats'),
    es: () => import('@locales/es/client.po?slice=stats'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=stats'),
    pl: () => import('@locales/pl/client.po?slice=stats'),
    ru: () => import('@locales/ru/client.po?slice=stats'),
    tr: () => import('@locales/tr/client.po?slice=stats'),
    ja: () => import('@locales/ja/client.po?slice=stats'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=stats'),
    ko: () => import('@locales/ko/client.po?slice=stats'),
  },
  health: {
    en: () => import('@locales/en/client.po?slice=health'),
    de: () => import('@locales/de/client.po?slice=health'),
    fr: () => import('@locales/fr/client.po?slice=health'),
    es: () => import('@locales/es/client.po?slice=health'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=health'),
    pl: () => import('@locales/pl/client.po?slice=health'),
    ru: () => import('@locales/ru/client.po?slice=health'),
    tr: () => import('@locales/tr/client.po?slice=health'),
    ja: () => import('@locales/ja/client.po?slice=health'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=health'),
    ko: () => import('@locales/ko/client.po?slice=health'),
  },
  ops: {
    en: () => import('@locales/en/client.po?slice=ops'),
    de: () => import('@locales/de/client.po?slice=ops'),
    fr: () => import('@locales/fr/client.po?slice=ops'),
    es: () => import('@locales/es/client.po?slice=ops'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=ops'),
    pl: () => import('@locales/pl/client.po?slice=ops'),
    ru: () => import('@locales/ru/client.po?slice=ops'),
    tr: () => import('@locales/tr/client.po?slice=ops'),
    ja: () => import('@locales/ja/client.po?slice=ops'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=ops'),
    ko: () => import('@locales/ko/client.po?slice=ops'),
  },
  discover: {
    en: () => import('@locales/en/client.po?slice=discover'),
    de: () => import('@locales/de/client.po?slice=discover'),
    fr: () => import('@locales/fr/client.po?slice=discover'),
    es: () => import('@locales/es/client.po?slice=discover'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=discover'),
    pl: () => import('@locales/pl/client.po?slice=discover'),
    ru: () => import('@locales/ru/client.po?slice=discover'),
    tr: () => import('@locales/tr/client.po?slice=discover'),
    ja: () => import('@locales/ja/client.po?slice=discover'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=discover'),
    ko: () => import('@locales/ko/client.po?slice=discover'),
  },
  glossary: {
    en: () => import('@locales/en/client.po?slice=glossary'),
    de: () => import('@locales/de/client.po?slice=glossary'),
    fr: () => import('@locales/fr/client.po?slice=glossary'),
    es: () => import('@locales/es/client.po?slice=glossary'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=glossary'),
    pl: () => import('@locales/pl/client.po?slice=glossary'),
    ru: () => import('@locales/ru/client.po?slice=glossary'),
    tr: () => import('@locales/tr/client.po?slice=glossary'),
    ja: () => import('@locales/ja/client.po?slice=glossary'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=glossary'),
    ko: () => import('@locales/ko/client.po?slice=glossary'),
  },
  series: {
    en: () => import('@locales/en/client.po?slice=series'),
    de: () => import('@locales/de/client.po?slice=series'),
    fr: () => import('@locales/fr/client.po?slice=series'),
    es: () => import('@locales/es/client.po?slice=series'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=series'),
    pl: () => import('@locales/pl/client.po?slice=series'),
    ru: () => import('@locales/ru/client.po?slice=series'),
    tr: () => import('@locales/tr/client.po?slice=series'),
    ja: () => import('@locales/ja/client.po?slice=series'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=series'),
    ko: () => import('@locales/ko/client.po?slice=series'),
  },
  reader: {
    en: () => import('@locales/en/client.po?slice=reader'),
    de: () => import('@locales/de/client.po?slice=reader'),
    fr: () => import('@locales/fr/client.po?slice=reader'),
    es: () => import('@locales/es/client.po?slice=reader'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=reader'),
    pl: () => import('@locales/pl/client.po?slice=reader'),
    ru: () => import('@locales/ru/client.po?slice=reader'),
    tr: () => import('@locales/tr/client.po?slice=reader'),
    ja: () => import('@locales/ja/client.po?slice=reader'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=reader'),
    ko: () => import('@locales/ko/client.po?slice=reader'),
  },
  activity: {
    en: () => import('@locales/en/client.po?slice=activity'),
    de: () => import('@locales/de/client.po?slice=activity'),
    fr: () => import('@locales/fr/client.po?slice=activity'),
    es: () => import('@locales/es/client.po?slice=activity'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=activity'),
    pl: () => import('@locales/pl/client.po?slice=activity'),
    ru: () => import('@locales/ru/client.po?slice=activity'),
    tr: () => import('@locales/tr/client.po?slice=activity'),
    ja: () => import('@locales/ja/client.po?slice=activity'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=activity'),
    ko: () => import('@locales/ko/client.po?slice=activity'),
  },
  setup: {
    en: () => import('@locales/en/client.po?slice=setup'),
    de: () => import('@locales/de/client.po?slice=setup'),
    fr: () => import('@locales/fr/client.po?slice=setup'),
    es: () => import('@locales/es/client.po?slice=setup'),
    'pt-BR': () => import('@locales/pt-BR/client.po?slice=setup'),
    pl: () => import('@locales/pl/client.po?slice=setup'),
    ru: () => import('@locales/ru/client.po?slice=setup'),
    tr: () => import('@locales/tr/client.po?slice=setup'),
    ja: () => import('@locales/ja/client.po?slice=setup'),
    'zh-Hans': () => import('@locales/zh-Hans/client.po?slice=setup'),
    ko: () => import('@locales/ko/client.po?slice=setup'),
  },
}

const neededGroups = new Set<CatalogGroup>()
const loadedSlices = new Map<LocaleCode, Set<CatalogGroup | 'core'>>()
const inFlight = new Map<string, Promise<void>>()
let activeLocale: LocaleCode = DEFAULT_LOCALE
let loadSeq = 0

function loadedSet(locale: LocaleCode) {
  let set = loadedSlices.get(locale)
  if (!set) {
    set = new Set()
    loadedSlices.set(locale, set)
  }
  return set
}

/** Ids something asked for before their slice had landed. */
const missedIds = new Set<string>()
i18n.on('missing', ({ id }) => missedIds.add(id))

/**
 * `i18n.load` re-renders every component that reads text. Slices land while the app is idle, mostly
 * for pages nobody has opened yet, so only one that brings a missed id is worth that.
 */
function addMessages(locale: LocaleCode, messages: Record<string, string>) {
  if (i18n.locale !== locale || !loadedSet(locale).has('core')) {
    i18n.load(locale, messages)
    return
  }
  Object.assign(i18n.messages, messages)
  let awaited = false
  for (const id of missedIds) {
    if (Object.hasOwn(messages, id)) {
      missedIds.delete(id)
      awaited = true
    }
  }
  if (awaited) i18n.activate(locale)
}

function loadSlice(locale: LocaleCode, slice: CatalogGroup | 'core'): Promise<void> {
  const set = loadedSet(locale)
  if (set.has(slice)) return Promise.resolve()
  const key = `${locale}:${slice}`
  let pending = inFlight.get(key)
  if (!pending) {
    const loader = slice === 'core' ? CORE_LOADERS[locale] : GROUP_LOADERS[slice][locale]
    pending = loader()
      .then(({ messages }) => {
        addMessages(locale, messages)
        set.add(slice)
      })
      .finally(() => {
        inFlight.delete(key)
      })
    inFlight.set(key, pending)
  }
  return pending
}

/**
 * Loads the core catalogue for `locale` and activates it immediately, then loads any route slices
 * already opened in this session. Keeping core independent of optional slices ensures an offline
 * direct navigation still activates the cached language instead of falling back to English; failed
 * optional slices stay unloaded so they retry automatically once back online.
 */
export async function loadLocale(locale: LocaleCode): Promise<void> {
  const seq = ++loadSeq
  await loadSlice(locale, 'core')
  if (seq !== loadSeq) return
  activeLocale = locale
  i18n.activate(locale)

  await Promise.allSettled([...neededGroups].map((g) => loadSlice(locale, g)))
}

/**
 * Loads a lazy route's message slice for the current locale before the route mounts, so no frame
 * renders untranslated keys. Also remembers the slice so later language switches load it too.
 */
export async function ensureCatalogGroup(group: CatalogGroup): Promise<void> {
  neededGroups.add(group)
  while (true) {
    const target = activeLocale
    await loadSlice(target, group)
    if (target === activeLocale) return
  }
}

/** Loads every slice for `locale`. Used by Storybook, where stories mount lazy components directly. */
export async function loadFullLocale(locale: LocaleCode): Promise<void> {
  const seq = ++loadSeq
  for (const g of ALL_GROUPS) neededGroups.add(g)
  await Promise.all([loadSlice(locale, 'core'), ...ALL_GROUPS.map((g) => loadSlice(locale, g))])
  if (seq !== loadSeq) return
  activeLocale = locale
  i18n.activate(locale)
}

export { i18n }
