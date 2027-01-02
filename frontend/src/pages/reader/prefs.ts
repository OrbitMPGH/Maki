import { useCallback, useEffect, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { apiPut } from '../../api/apiHelpers'
import { readerSettingsQuery } from '../../api/reader'
import type { PrefsSource, ReaderManifest, ResolvedReaderPrefs } from '../../api/reader'
import { useReadingProfiles, type ReadingProfile } from '../../api/readingProfiles'
import type { QualityTierName } from '../../api/upgrades'
import type { TapLayout } from './tapZones'

export type ReaderMode = 'paged' | 'double' | 'vertical'
export type ReaderDirection = 'ltr' | 'rtl'
export type ReaderFit = 'width' | 'height' | 'screen' | 'original'
export type ReaderFilter = 'none' | 'grayscale' | 'sepia' | 'invert'
export type ReaderSplitWide = 'off' | 'split' | 'rotate'
export type ReaderEnhance = 'off' | 'auto' | 'always'
export type EnhanceMethod =
  | 'a4k-s'
  | 'a4k-m'
  | 'a4k-a'
  | 'server:span-s'
  | 'server:realesrgan-av3'
  | 'server:maki-2x'
  | 'server:maki-2x-pro'
export type EnhanceFallback = 'a4k-s' | 'a4k-m' | 'a4k-a' | 'off'
export type EnhanceProgress = 'line' | 'detailed' | 'off'

export interface ReaderPrefs {
  mode: ReaderMode
  direction: ReaderDirection
  fit: ReaderFit
  /** Gap between pages in continuous mode, in px. */
  pageGap: number
  /** How many pages ahead to warm the browser cache with. */
  preload: number
  tapZones: boolean
  showPageNumber: boolean
  autoNextChapter: boolean
  /** Flash the chapter name over the page on entering it. */
  chapterBanner: boolean
  background: string
  /** Percent scale on top of the '1:1' fit; meaningless for the other fits, which already size to the viewport. */
  scale: number
  /** Percent the page images are dimmed by; 0 leaves them untouched. */
  dim: number
  filter: ReaderFilter
  /** Hold a screen wake lock while reading, where the browser offers one. */
  keepAwake: boolean
  /** Single-page mode only: show a wide page whole, as two halves in reading order, or turned a quarter. */
  splitWide: ReaderSplitWide
  /** Trim uniform white or black margins, in the paged layouts only. */
  cropBorders: boolean
  /** Open a chapter of very tall pages in continuous mode. The server fills it per layer: on for the defaults, off for a profile or override that never set it. */
  autoWebtoon: boolean
  /** Sharpen soft pages: never, only when a page is shown larger than its source or looks blurry, or always. */
  enhance: ReaderEnhance
  /** Browser shader preset (`a4k-*`) or a model on the server (`server:*`). */
  enhanceMethod: EnhanceMethod
  /** Whether the reader picked `enhanceMethod` themselves; until they do they get the server's default model. */
  enhanceMethodPicked?: boolean
  /** The browser preset a server method shows until its upscale is ready, or `off` for the plain page. */
  enhanceFallback: EnhanceFallback
  /** Chapters whose file has one of these quality tiers are never enhanced. */
  enhanceSkipTiers: QualityTierName[]
  /** How a server upscale in progress shows while the bars are hidden. The toolbar shows it whenever they are up. */
  enhanceProgress: EnhanceProgress
  /** Show the chapter's notes in the margin beside the page when the screen leaves room. */
  notesBeside: boolean
  /** With a server method, keep upscaling the rest of the open chapter behind the window. Leaving cancels what is left. */
  enhanceWholeChapter: boolean
  /** Jump past the recap of the previous chapter at a chapter's start instead of offering a button. */
  autoSkipRecap: boolean
  /** In Continuous, show the chapter's progress as a rail down the screen's edge that can be dragged to seek. */
  progressRail: boolean
  adaptiveScroll: boolean
  /** How the page divides into tap zones in Single and Double. */
  tapLayout: TapLayout
  /** The side zones' share of the page, in percent. */
  tapWidth: number
  /** Swap the back and forward zones. */
  tapInvert: boolean
  /** Leave out the credit and notice pages that repeat at the start or end of a series' chapters. */
  hideCredits: boolean
  /** Continuous only: the widest Fit width and Fit screen draw a page, in CSS px. 0 is no limit. */
  maxWidth: number
}

/**
 * The page backgrounds. OLED is true black so the panel edge disappears on an OLED panel. Auto is
 * not a colour: the reader paints the edge colour of the page on screen (`useReaderGround`).
 */
export const BACKGROUNDS = {
  dark: '#0a0a0b',
  oled: '#000000',
  white: '#ffffff',
  grey: '#8c8c90',
  auto: 'auto',
} as const

export type BackgroundChoice = keyof typeof BACKGROUNDS

/** Which background a stored value is; anything unknown reads as the default dark. */
export function backgroundChoice(value: string): BackgroundChoice {
  return (Object.keys(BACKGROUNDS) as BackgroundChoice[]).find((key) => BACKGROUNDS[key] === value) ?? 'dark'
}

/**
 * The fallback under everything, used only for the moment before the manifest arrives and as the
 * base for a merge. What a series actually opens with is resolved on the server: its own override,
 * then a pinned reading profile, then the profile claiming its type, then these.
 */
/** Maki 2x; the reader shows `enhanceFallback` wherever the server does not offer it. */
export const DEFAULT_ENHANCE_METHOD: EnhanceMethod = 'server:maki-2x'

export const DEFAULT_PREFS: ReaderPrefs = {
  mode: 'paged',
  direction: 'rtl',
  fit: 'height',
  pageGap: 0,
  preload: 3,
  tapZones: true,
  showPageNumber: true,
  autoNextChapter: true,
  chapterBanner: true,
  background: BACKGROUNDS.dark,
  scale: 100,
  dim: 0,
  filter: 'none',
  keepAwake: true,
  splitWide: 'off',
  cropBorders: false,
  autoWebtoon: true,
  enhance: 'off',
  enhanceMethod: DEFAULT_ENHANCE_METHOD,
  enhanceFallback: 'a4k-m',
  enhanceSkipTiers: ['volume'],
  enhanceProgress: 'line',
  notesBeside: true,
  enhanceWholeChapter: false,
  autoSkipRecap: false,
  progressRail: false,
  adaptiveScroll: true,
  tapLayout: 'sides',
  tapWidth: 33,
  tapInvert: false,
  hideCredits: false,
  maxWidth: 0,
}

/** The Max page width slider's range. The top of it stores 0, no limit, as the server does. */
export const MAX_WIDTH_MIN = 400
export const MAX_WIDTH_MAX = 2000

/** The enhance level a chapter actually gets: off when its file's tier is one the prefs skip. */
export function enhanceFor(prefs: Pick<ReaderPrefs, 'enhance' | 'enhanceSkipTiers'>, tier: QualityTierName | undefined): ReaderEnhance {
  return tier && prefs.enhanceSkipTiers.includes(tier) ? 'off' : prefs.enhance
}

/** The CSS filter for the page images, or undefined when the prefs ask for none. */
export function toneFilter(prefs: Pick<ReaderPrefs, 'dim' | 'filter'>): string | undefined {
  const parts: string[] = []
  if (prefs.dim > 0) parts.push(`brightness(${(100 - prefs.dim) / 100})`)
  if (prefs.filter === 'grayscale') parts.push('grayscale(1)')
  else if (prefs.filter === 'sepia') parts.push('sepia(1)')
  else if (prefs.filter === 'invert') parts.push('invert(1) hue-rotate(180deg)')
  return parts.length > 0 ? parts.join(' ') : undefined
}

/**
 * What the reader's picker is set to. `'auto'` means nothing series-specific: the series' type
 * chooses a profile, or the global defaults apply. A number is a profile pinned to this series by
 * hand, and `'series'` is an ad-hoc override belonging to this series alone.
 */
export type PrefsSelection = 'auto' | 'series' | number

const SAVE_DEBOUNCE_MS = 700

/** The picker value implied by a resolution: a pin beats auto, an override beats both. */
function selectionOf(resolved: Resolution): PrefsSelection {
  if (resolved.source === 'Series') return 'series'
  return resolved.pinnedProfileId ?? 'auto'
}

interface Resolution {
  source: PrefsSource
  profileId: number | null
  pinnedProfileId: number | null
  autoProfileId: number | null
}

/**
 * Reader preferences, persisted on the server. Edits go to whatever is currently in force, which is
 * the whole point of profiles: tuning the reader while a manhwa is open retunes the Webtoon profile
 * and therefore every manhwa, instead of leaving a per-series override behind on each one.
 *
 * The three destinations, in the order the server resolves them:
 * - an ad-hoc override on this series (`PUT reader/series/{id}/prefs`)
 * - the reading profile in force, pinned or auto-selected (`PUT readingprofiles/{id}`)
 * - the user's global defaults (`PUT settings/reader`)
 */
export function useReaderPrefs(manifest: ReaderManifest | undefined, settled = true) {
  const [prefs, setPrefs] = useState<ReaderPrefs>(DEFAULT_PREFS)
  const [resolved, setResolved] = useState<Resolution>({
    source: 'Global',
    profileId: null,
    pinnedProfileId: null,
    autoProfileId: null,
  })
  const seriesId = manifest?.seriesId
  const { data: profiles } = useReadingProfiles()
  const queryClient = useQueryClient()

  // Adopt the server's copy once per series; re-adopting on every manifest (i.e. every chapter
  // turn) would throw away an unsaved in-session change. Waits for the manifest fetch to settle: a
  // reopen is served the cached manifest first, and its prefs predate whatever was saved since.
  const adoptedFor = useRef<number | null>(null)

  // Read through a ref so the debounced save always writes to the destination in force at the time
  // it fires, not the one captured when the first keystroke of a burst landed.
  const target = useRef<{ resolved: Resolution; profiles: ReadingProfile[] | undefined }>({
    resolved,
    profiles,
  })
  target.current = { resolved, profiles }
  // An edit aimed at a profile whose list has not loaded yet, written once it has.
  const deferred = useRef<{ next: ReaderPrefs; to: Resolution } | null>(null)

  const save = useCallback(
    (next: ReaderPrefs, current = target.current.resolved) => {
      const { profiles: known } = target.current

      // The series these prefs were adopted for: another one's manifest can be here already.
      if (current.source === 'Series' && adoptedFor.current) {
        void apiPut(`/reader/series/${adoptedFor.current}/prefs`, { prefs: next }).catch(() => {})
        return
      }

      // A profile write is a full replace, so its name and type claims have to be resent. Without
      // the list the edit waits for it: writing the global defaults instead would overwrite them
      // with this profile's values.
      if (current.source === 'Profile') {
        if (!known) {
          deferred.current = { next, to: current }
          return
        }
        const profile = known.find((p) => p.id === current.profileId)
        if (!profile) return
        void apiPut(
          `/readingprofiles/${profile.id}`,
          { name: profile.name, prefs: next, seriesTypes: profile.seriesTypes },
        )
          .then(() => queryClient.invalidateQueries({ queryKey: ['reading-profiles'] }))
          .catch(() => {})
        return
      }

      // The global write carries the push-back setting, which lives on the same endpoint but is
      // never edited here. It is read fresh at write time (silently: the reader has no place for a
      // toast), falls back to the last copy the app saw, and drops the save when there is none
      // rather than guessing a value that would switch push-back off.
      void queryClient
        .fetchQuery({ ...readerSettingsQuery, staleTime: 0, meta: { silent: true } })
        .catch(() => queryClient.getQueryData(readerSettingsQuery.queryKey))
        .then((settings) => {
          if (!settings) return
          return apiPut('/settings/reader', { defaults: next, pushToKavita: settings.pushToKavita }).then(() =>
            queryClient.invalidateQueries({ queryKey: ['settings', 'reader'] }),
          )
        })
        .catch(() => {})
    },
    [queryClient],
  )

  useEffect(() => {
    if (!profiles || !deferred.current) return
    const { next, to } = deferred.current
    deferred.current = null
    save(next, to)
  }, [profiles, save])

  const timer = useRef<ReturnType<typeof setTimeout> | null>(null)
  const prefsRef = useRef(prefs)
  prefsRef.current = prefs
  // Writes a queued edit at once, for a move to another destination.
  const flush = useCallback(() => {
    if (!timer.current) return
    clearTimeout(timer.current)
    timer.current = null
    save(prefsRef.current)
  }, [save])

  useEffect(() => {
    if (!manifest || !settled || adoptedFor.current === manifest.seriesId) return
    flush()
    adoptedFor.current = manifest.seriesId
    setPrefs({ ...DEFAULT_PREFS, ...manifest.prefs })
    setResolved({
      source: manifest.prefsSource,
      profileId: manifest.profileId,
      pinnedProfileId: manifest.pinnedProfileId,
      autoProfileId: manifest.autoProfileId,
    })
  }, [manifest, settled, flush])

  const update = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      // Before the server's copy is adopted `current` is DEFAULT_PREFS, and saving that plus one
      // change would overwrite the user's real settings.
      if (adoptedFor.current === null) return
      const next = { ...prefsRef.current, ...patch }
      prefsRef.current = next
      setPrefs(next)
      if (timer.current) clearTimeout(timer.current)
      timer.current = setTimeout(() => {
        timer.current = null
        save(next)
      }, SAVE_DEBOUNCE_MS)
    },
    [save],
  )

  // The next series of a sitting can be on screen by the time a save is answered.
  const adopt = useCallback((savedFor: number, answer: ResolvedReaderPrefs) => {
    if (adoptedFor.current !== savedFor) return
    setPrefs({ ...DEFAULT_PREFS, ...answer.prefs })
    setResolved(answer)
  }, [])

  /**
   * Saves a change as this series' own override, moving the series there first if it was on a
   * profile or the global defaults. For choices that only make sense for the one series.
   */
  const keepForSeries = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      if (!seriesId || adoptedFor.current !== seriesId) return
      if (target.current.resolved.source === 'Series') {
        update(patch)
        return
      }
      // A queued edit was made against the old destination, so it goes there before the move.
      flush()
      const next = { ...prefsRef.current, ...patch }
      prefsRef.current = next
      setPrefs(next)
      void apiPut<ResolvedReaderPrefs>(`/reader/series/${seriesId}/prefs`, { prefs: next })
        .then((answer) => adopt(seriesId, answer))
        .catch(() => {})
    },
    [seriesId, update, flush, adopt],
  )

  /**
   * Repoints the series at a different source of settings. The server re-resolves and hands back
   * the answer, so the reader shows what it will actually open with next time rather than the
   * client guessing.
   */
  const setSelection = useCallback(
    (next: PrefsSelection) => {
      if (!seriesId || adoptedFor.current !== seriesId) return

      // Any queued knob edit belongs to the destination being left behind. Flushing it would write
      // it somewhere new; dropping it is what the user asked for by switching.
      if (timer.current) clearTimeout(timer.current)
      timer.current = null
      deferred.current = null

      const request =
        next === 'series'
          ? // Carry the current look across, so switching to a per-series override starts from
            // what is on screen instead of snapping to defaults.
            apiPut<ResolvedReaderPrefs>(`/reader/series/${seriesId}/prefs`, { prefs })
          : apiPut<ResolvedReaderPrefs>(`/reader/series/${seriesId}/profile`, {
              profileId: next === 'auto' ? null : next,
            })

      void request
        .then((answer) => adopt(seriesId, answer))
        .catch(() => {})
    },
    [prefs, seriesId, adopt],
  )

  return {
    prefs,
    update,
    keepForSeries,
    selection: selectionOf(resolved),
    setSelection,
    /** Which of the three destinations an edit lands in, for the "applies to" hint. */
    source: resolved.source,
    /** The profile the series' type picks, so "Auto" can say which one that is. */
    autoProfileId: resolved.autoProfileId,
    profiles: profiles ?? [],
  }
}
