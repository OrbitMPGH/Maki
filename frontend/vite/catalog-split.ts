import { createHash } from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Plugin } from 'vite'
import { getConfig, type LinguiConfigNormalized } from '@lingui/conf'
import {
  createCompilationErrorMessage,
  createCompiledCatalog,
  getCatalogDependentFiles,
  getCatalogForFile,
  getCatalogs,
} from '@lingui/cli/api'

export type CatalogSlice =
  | 'core'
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

const VALID_SLICES = new Set<CatalogSlice>([
  'core',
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
])

// Maps a PO `#: src/...` source path to a lazy catalog slice, or `core` if it can render during boot
// or on offline routes without loading that slice. A message only moves to a lazy slice when EVERY
// one of its source references belongs to that same slice.
function sliceForOrigin(file: string): CatalogSlice {
  const norm = file.replaceAll('\\', '/')

  if (norm.startsWith('src/lib/glossary/') || norm.startsWith('src/components/glossary/')) {
    return 'glossary'
  }
  if (
    norm === 'src/pages/SettingsPage.tsx' ||
    norm.startsWith('src/pages/settings/') ||
    // The search window lists every setting, so it loads this slice with its own code.
    norm.startsWith('src/components/palette/') ||
    (norm.startsWith('src/components/settings/') &&
      norm !== 'src/components/settings/RatingCategoriesModal.tsx' &&
      norm !== 'src/components/settings/SaveButton.tsx') ||
    norm === 'src/components/ConnectionSettingsCard.tsx' ||
    norm === 'src/components/ImportListsSection.tsx' ||
    norm === 'src/components/NotificationsSection.tsx' ||
    norm === 'src/pages/PageConversionWizardPage.tsx' ||
    (norm.startsWith('src/components/pageconversion/') && norm !== 'src/components/pageconversion/labels.ts')
  ) {
    return 'settings'
  }
  if (
    norm === 'src/pages/StatsPage.tsx' ||
    norm.startsWith('src/pages/rewind/') ||
    (norm.startsWith('src/pages/stats/') &&
      norm !== 'src/pages/stats/ReadingHeatmap.tsx' &&
      norm !== 'src/pages/stats/StatsRange.ts' &&
      norm !== 'src/pages/stats/AchievementBadge.tsx' &&
      norm !== 'src/pages/stats/StatsSection.tsx' &&
      norm !== 'src/pages/stats/SeriesLink.tsx' &&
      norm !== 'src/pages/stats/sections/ProgressSection.tsx')
  ) {
    return 'stats'
  }
  if (norm.startsWith('src/pages/health/') || norm.startsWith('src/components/health/')) {
    return 'health'
  }
  if (
    norm === 'src/pages/ImportPage.tsx' ||
    norm.startsWith('src/components/import/') ||
    norm === 'src/pages/ScrobblePage.tsx' ||
    norm.startsWith('src/components/scrobble/')
  ) {
    return 'ops'
  }
  if (norm.startsWith('src/pages/discover/') && norm !== 'src/pages/discover/SignalStatus.tsx') {
    return 'discover'
  }
  if (
    norm.startsWith('src/pages/series/') ||
    norm === 'src/components/SourceMappingsSection.tsx' ||
    norm === 'src/components/SourceCompareModal.tsx' ||
    norm === 'src/components/SourceLinkModal.tsx' ||
    norm === 'src/components/RemoveSourceDialogs.tsx' ||
    norm === 'src/components/RelinkFilesModal.tsx' ||
    norm === 'src/components/ManageSourcesModal.tsx' ||
    norm === 'src/components/SeriesFilesSection.tsx'
  ) {
    return 'series'
  }
  if (
    (norm.startsWith('src/pages/reader/') &&
      norm !== 'src/pages/reader/TapZoneSettings.tsx' &&
      norm !== 'src/pages/reader/prefs.ts') ||
    norm.startsWith('src/components/reader/')
  ) {
    return 'reader'
  }
  if (
    norm.startsWith('src/pages/activity/') ||
    norm === 'src/components/ImportReviewModal.tsx'
  ) {
    return 'activity'
  }
  if (
    norm === 'src/components/SetupWizard.tsx' ||
    norm === 'src/pages/SetupAccountPage.tsx' ||
    norm === 'src/pages/LoginPage.tsx' ||
    norm === 'src/auth/OfflineStartPage.tsx' ||
    norm === 'src/pages/MetadataGatePage.tsx' ||
    norm === 'src/components/auth/AuthFrame.tsx'
  ) {
    return 'setup'
  }

  return 'core'
}

const PO_REGEX = /\.po(?:\?slice=([\w-]+))?$/

/**
 * Replaces `@lingui/vite-plugin`'s catalog loader so each locale's `client.po` splits into:
 * - `catalog-<locale>-[hash].js` (`core` messages, loaded on boot; one per locale for Docker checks)
 * - `locale-<slice>-<locale>-[hash].js` (messages exclusive to a lazy route or overlay)
 *
 * The partition is computed once from `sourceLocale` (`en`) origins, so every locale splits on the
 * exact same message IDs and every message lands in exactly one slice.
 */
export function splitCatalogs({ diskCache = false } = {}): Plugin {
  let config: LinguiConfigNormalized
  let useDiskCache = diskCache
  let cacheDir = ''
  let pluginStamp = ''
  let originSlicesPromise: Promise<Map<string, CatalogSlice>> | null = null
  const translationsCache = new Map<string, Promise<Record<string, string>>>()

  const resetCaches = () => {
    originSlicesPromise = null
    translationsCache.clear()
  }

  const getOriginSlices = (catalogPath: string): Promise<Map<string, CatalogSlice>> => {
    if (originSlicesPromise) return originSlicesPromise
    originSlicesPromise = (async () => {
      const catalogs = await getCatalogs(config)
      const fileCatalog = getCatalogForFile(catalogPath, catalogs)
      const catalog = fileCatalog?.catalog ?? catalogs[0]
      const sourceLocale = config.sourceLocale ?? 'en'
      const sourceEntries = (await catalog.read(sourceLocale)) ?? {}
      const map = new Map<string, CatalogSlice>()
      for (const [id, entry] of Object.entries(sourceEntries)) {
        const origins = entry?.origin ?? []
        if (origins.length === 0) {
          map.set(id, 'core')
          continue
        }
        let assigned: CatalogSlice | null = null
        for (const [file] of origins) {
          const s = sliceForOrigin(file)
          if (assigned === null) assigned = s
          else if (assigned !== s) {
            assigned = 'core'
            break
          }
        }
        map.set(id, assigned ?? 'core')
      }
      return map
    })()
    return originSlicesPromise
  }

  return {
    name: 'maki:split-catalogs',
    enforce: 'pre',
    configResolved(resolved) {
      config = getConfig()
      useDiskCache = diskCache || resolved.command === 'serve'
      cacheDir = path.join(resolved.root, 'node_modules/.cache/maki-catalog-split')
      try {
        const selfStat = fs.statSync(fileURLToPath(import.meta.url))
        pluginStamp = `${selfStat.size}-${selfStat.mtimeMs}`
      } catch {
        pluginStamp = '0'
      }
      resetCaches()
    },
    handleHotUpdate(ctx) {
      if (ctx.file.endsWith('.po')) resetCaches()
    },
    transform: {
      filter: {
        id: PO_REGEX,
      },
      async handler(_src, id) {
        const match = PO_REGEX.exec(id)
        if (!match) return null

        const slice = (match[1] ?? 'core') as CatalogSlice
        if (!VALID_SLICES.has(slice)) {
          throw new Error(`Unknown catalog slice "${slice}" in ${id}`)
        }

        const cleanId = id.split('?')[0]
        const sourceLocale = config.sourceLocale ?? 'en'
        let diskCachePath: string | null = null
        if (useDiskCache && cacheDir) {
          try {
            const targetStat = fs.statSync(cleanId)
            const sourcePoPath = path.join(path.dirname(path.dirname(cleanId)), sourceLocale, path.basename(cleanId))
            const sourceStat = cleanId === sourcePoPath ? targetStat : fs.statSync(sourcePoPath)
            const keyHash = createHash('sha1')
              .update(`${cleanId}|${slice}|${targetStat.size}:${targetStat.mtimeMs}|${sourceStat.size}:${sourceStat.mtimeMs}|${pluginStamp}`)
              .digest('hex')
              .slice(0, 16)
            diskCachePath = path.join(cacheDir, `${keyHash}.js`)
            if (fs.existsSync(diskCachePath)) {
              this.addWatchFile(cleanId)
              if (sourcePoPath !== cleanId) this.addWatchFile(sourcePoPath)
              return {
                code: fs.readFileSync(diskCachePath, 'utf8'),
                map: null,
                moduleType: 'js',
              }
            }
          } catch {
            diskCachePath = null
          }
        }

        const catalogRelativePath = path.relative(config.rootDir, cleanId)
        const fileCatalog = getCatalogForFile(catalogRelativePath, await getCatalogs(config))
        if (!fileCatalog) {
          throw new Error(`Requested resource ${catalogRelativePath} is not matched to any catalog in lingui.config.js`)
        }

        const { locale, catalog } = fileCatalog
        const deps = await getCatalogDependentFiles(catalog, locale)
        for (const file of deps) this.addWatchFile(file)

        const cacheKey = `${catalogRelativePath}:${locale}`
        let messagesPromise = translationsCache.get(cacheKey)
        if (!messagesPromise) {
          messagesPromise = catalog
            .getTranslations(locale, {
              fallbackLocales: config.fallbackLocales,
              sourceLocale: config.sourceLocale,
            })
            .then((r) => r.messages as Record<string, string>)
          translationsCache.set(cacheKey, messagesPromise)
        }

        const [allMessages, originSlices] = await Promise.all([
          messagesPromise,
          getOriginSlices(catalogRelativePath),
        ])

        const subset: Record<string, string> = {}
        for (const [msgId, value] of Object.entries(allMessages)) {
          const assigned = originSlices.get(msgId) ?? 'core'
          if (assigned === slice) subset[msgId] = value
        }

        const pseudoLocaleConfig = config.pseudoLocale?.find((item) => item.locale === locale)
        const { source: code, errors } = createCompiledCatalog(locale, subset, {
          namespace: 'es',
          pseudoLocale: pseudoLocaleConfig?.locale,
          pseudoLocaleOptions: pseudoLocaleConfig?.options,
        })
        if (errors.length) {
          this.warn(createCompilationErrorMessage(locale, errors))
        }

        if (diskCachePath) {
          const tmp = `${diskCachePath}.${process.pid}.tmp`
          try {
            fs.mkdirSync(cacheDir, { recursive: true })
            fs.writeFileSync(tmp, code, 'utf8')
            fs.renameSync(tmp, diskCachePath)
          } catch {
            // Non-fatal cache write race between concurrent shards.
            try { fs.unlinkSync(tmp) } catch { /* ignore */ }
          }
        }

        return {
          code,
          map: null,
          moduleType: 'js',
        }
      },
    },
  }
}
