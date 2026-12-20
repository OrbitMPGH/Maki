import { useCallback, useEffect, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api } from '../../api/client'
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
export type EnhanceFallback = 'a4k-s' | 'a4k-m' | 'a4k-a' | 'off'
export type EnhanceProgress = 'line' | 'detailed' | 'off'
export interface ReaderPrefs {
  mode: ReaderMode; direction: ReaderDirection; fit: ReaderFit; pageGap: number; preload: number; tapZones: boolean;
  showPageNumber: boolean; autoNextChapter: boolean; chapterBanner: boolean; background: string; scale: number; dim: number;
  filter: ReaderFilter; keepAwake: boolean; splitWide: ReaderSplitWide; cropBorders: boolean; autoWebtoon: boolean; enhance: ReaderEnhance;
  enhanceMethod: EnhanceMethod; enhanceMethodPicked?: boolean; enhanceFallback: EnhanceFallback; enhanceSkipTiers: QualityTierName[];
  enhanceProgress: EnhanceProgress; notesBeside: boolean; enhanceWholeChapter: boolean; autoSkipRecap: boolean; progressRail: boolean;
  adaptiveScroll: boolean; tapLayout: TapLayout; tapWidth: number; tapInvert: boolean; hideCredits: boolean; maxWidth: number;
}
export const BACKGROUNDS = { dark: '#0a0a0b', oled: '#000000', white: '#ffffff', grey: '#8c8c90', auto: 'auto' } as const
export type BackgroundChoice = keyof typeof BACKGROUNDS

export function backgroundChoice(value: string): BackgroundChoice { return (Object.keys(BACKGROUNDS) as BackgroundChoice[]).find((key) => BACKGROUNDS[key] === value) ?? 'dark' }
export const DEFAULT_ENHANCE_METHOD: EnhanceMethod = 'server:maki-2x'
export const DEFAULT_PREFS: ReaderPrefs = {
  mode: 'paged', direction: 'rtl', fit: 'height', pageGap: 0, preload: 3, tapZones: true, showPageNumber: true, autoNextChapter: true, chapterBanner: true,
  background: BACKGROUNDS.dark, scale: 100, dim: 0, filter: 'none', keepAwake: true, splitWide: 'off', cropBorders: false, autoWebtoon: true, enhance: 'off',
  enhanceMethod: DEFAULT_ENHANCE_METHOD, enhanceFallback: 'a4k-m', enhanceSkipTiers: ['volume'], enhanceProgress: 'line', notesBeside: true, enhanceWholeChapter: false,
  autoSkipRecap: false, progressRail: false, adaptiveScroll: true, tapLayout: 'sides', tapWidth: 33, tapInvert: false, hideCredits: false, maxWidth: 0,
}
export const MAX_WIDTH_MIN = 400
export const MAX_WIDTH_MAX = 2000

export function enhanceFor(prefs: Pick<ReaderPrefs, 'enhance' | 'enhanceSkipTiers'>, tier: QualityTierName | undefined): ReaderEnhance {
  return tier && prefs.enhanceSkipTiers.includes(tier) ? 'off' : prefs.enhance
}

export function toneFilter(prefs: Pick<ReaderPrefs, 'dim' | 'filter'>): string | undefined {
  const parts: string[] = []
  if (prefs.dim > 0) parts.push(`brightness(${(100 - prefs.dim) / 100})`)
  if (prefs.filter === 'grayscale') parts.push('grayscale(1)')
  else if (prefs.filter === 'sepia') parts.push('sepia(1)')
  else if (prefs.filter === 'invert') parts.push('invert(1) hue-rotate(180deg)')
  return parts.length > 0 ? parts.join(' ') : undefined
}
export type PrefsSelection = 'auto' | 'series' | number
const SAVE_DEBOUNCE_MS = 700

function selectionOf(resolved: Resolution): PrefsSelection {
  if (resolved.source === 'Series') return 'series'
  return resolved.pinnedProfileId ?? 'auto'
}
interface Resolution { source: PrefsSource; profileId: number | null; pinnedProfileId: number | null; autoProfileId: number | null }

export function useReaderPrefs(manifest: ReaderManifest | undefined, settled = true) {
  const [prefs, setPrefs] = useState<ReaderPrefs>(DEFAULT_PREFS)
  const [resolved, setResolved] = useState<Resolution>({ source: 'Global', profileId: null, pinnedProfileId: null, autoProfileId: null })
  const seriesId = manifest?.seriesId
  const { data: profiles } = useReadingProfiles()
  const queryClient = useQueryClient()
  const adoptedFor = useRef<number | null>(null)
  useEffect(() => {
    if (!manifest || !settled || adoptedFor.current === manifest.seriesId) return
    adoptedFor.current = manifest.seriesId
    setPrefs({ ...DEFAULT_PREFS, ...manifest.prefs })
    setResolved({ source: manifest.prefsSource, profileId: manifest.profileId, pinnedProfileId: manifest.pinnedProfileId, autoProfileId: manifest.autoProfileId })
  }, [manifest, settled])
  const target = useRef<{ resolved: Resolution; profiles: ReadingProfile[] | undefined }>({ resolved, profiles })
  target.current = { resolved, profiles }
  const deferred = useRef<ReaderPrefs | null>(null)
  const save = useCallback(
    (next: ReaderPrefs) => {
      const { resolved: current, profiles: known } = target.current
      if (current.source === 'Series' && seriesId) { void api(`/reader/series/${seriesId}/prefs`, { method: 'PUT', body: JSON.stringify({ prefs: next }) }).catch(() => {}); return }
      if (current.source === 'Profile') {
        if (!known) { deferred.current = next; return }
        const profile = known.find((p) => p.id === current.profileId)
        if (!profile) return
        void api(`/readingprofiles/${profile.id}`, { method: 'PUT', body: JSON.stringify({ name: profile.name, prefs: next, seriesTypes: profile.seriesTypes }) })
          .then(() => queryClient.invalidateQueries({ queryKey: ['reading-profiles'] }))
          .catch(() => {})
        return
      }
      void queryClient .fetchQuery({ ...readerSettingsQuery, staleTime: 0, meta: { silent: true } }) .catch(() => queryClient.getQueryData(readerSettingsQuery.queryKey))
        .then((settings) => {
          if (!settings) return
          return api('/settings/reader', { method: 'PUT', body: JSON.stringify({ defaults: next, pushToKavita: settings.pushToKavita }) }).then(() => queryClient.invalidateQueries({ queryKey: ['settings', 'reader'] }))
        })
        .catch(() => {})
    },
    [seriesId, queryClient],
  )
  useEffect(() => {
    if (!profiles || !deferred.current) return
    const next = deferred.current
    deferred.current = null
    save(next)
  }, [profiles, save])
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null)
  const prefsRef = useRef(prefs)
  prefsRef.current = prefs
  const update = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      if (adoptedFor.current === null) return
      const next = { ...prefsRef.current, ...patch }
      prefsRef.current = next
      setPrefs(next)
      if (timer.current) clearTimeout(timer.current)
      timer.current = setTimeout(() => save(next), SAVE_DEBOUNCE_MS)
    },
    [save],
  )
  const keepForSeries = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      if (!seriesId || adoptedFor.current === null) return
      if (target.current.resolved.source === 'Series') { update(patch); return }
      if (timer.current) { clearTimeout(timer.current); timer.current = null; save(prefsRef.current) }
      const next = { ...prefsRef.current, ...patch }
      prefsRef.current = next
      setPrefs(next)
      void api<ResolvedReaderPrefs>(`/reader/series/${seriesId}/prefs`, { method: 'PUT', body: JSON.stringify({ prefs: next }) })
        .then((answer) => { setPrefs({ ...DEFAULT_PREFS, ...answer.prefs }); setResolved(answer) })
        .catch(() => {})
    },
    [seriesId, update, save],
  )
  const setSelection = useCallback(
    (next: PrefsSelection) => {
      if (!seriesId || adoptedFor.current === null) return
      if (timer.current) clearTimeout(timer.current)
      deferred.current = null
      const request =
        next === 'series'
          ? api<ResolvedReaderPrefs>(`/reader/series/${seriesId}/prefs`, { method: 'PUT', body: JSON.stringify({ prefs }) })
          : api<ResolvedReaderPrefs>(`/reader/series/${seriesId}/profile`, { method: 'PUT', body: JSON.stringify({ profileId: next === 'auto' ? null : next }) })
      void request
        .then((answer) => { setPrefs({ ...DEFAULT_PREFS, ...answer.prefs }); setResolved(answer) })
        .catch(() => {})
    },
    [prefs, seriesId],
  )
  return { prefs, update, keepForSeries, selection: selectionOf(resolved), setSelection, source: resolved.source, autoProfileId: resolved.autoProfileId, profiles: profiles ?? [] }
}
