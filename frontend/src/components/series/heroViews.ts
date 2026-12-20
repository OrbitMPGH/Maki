import { useCallback, useEffect, useState } from 'react'
import type { LastPagesDto } from '../../api/reader'
import { formatPercent } from '../../format'
import { readStored, writeStored } from '../ui/viewPrefs'

const MAP_KEY = 'hero-progress-view'
const PAGES_KEY = (seriesId: number) => `hero-last-pages-${seriesId}`
const HINT_KEY = (seriesId: number) => `hero-last-pages-seen-${seriesId}`
const HOME_KEY = (seriesId: number) => `home-hero-panel-${seriesId}`
const MAP_EVENT = 'maki:hero-progress-view'

export function useChapterMapOpen(): [boolean, (open: boolean) => void] {
  const [open, setOpenState] = useState(() => readStored(MAP_KEY, ['map', 'bars'] as const, 'bars') === 'map')
  useEffect(() => {
    const sync = () => setOpenState(readStored(MAP_KEY, ['map', 'bars'] as const, 'bars') === 'map')
    window.addEventListener(MAP_EVENT, sync)
    return () => window.removeEventListener(MAP_EVENT, sync)
  }, [])
  const setOpen = useCallback((next: boolean) => { setOpenState(next); writeStored(MAP_KEY, next ? 'map' : 'bars'); window.dispatchEvent(new Event(MAP_EVENT)) }, [])
  return [open, setOpen]
}

export function useLastPagesOpen(seriesId: number, mature: boolean): [boolean, (open: boolean) => void] {
  const stored = () => readStored(PAGES_KEY(seriesId), ['1', '0'] as const, '0') === '1'
  const [state, setState] = useState<{ seriesId: number; chosen: boolean | null }>({ seriesId, chosen: null })
  const current = state.seriesId === seriesId ? state : { seriesId, chosen: null }
  if (current !== state) setState(current)
  const setOpen = useCallback(
    (open: boolean) => {
      setState({ seriesId, chosen: open })
      writeStored(PAGES_KEY(seriesId), open ? '1' : '0')
      if (open) writeStored(HINT_KEY(seriesId), '1')
    },
    [seriesId],
  )
  return [current.chosen ?? (!mature && stored()), setOpen]
}

export function lastPagesHintDue(seriesId: number): boolean { return readStored(HINT_KEY(seriesId), ['1', '0'] as const, '0') !== '1' }
export type HomeHeroPanel = 'none' | 'pages' | 'map'
const HOME_PANELS = ['none', 'pages', 'map'] as const

export function useHomeHeroPanel(seriesId: number, mature: boolean): [HomeHeroPanel, (panel: HomeHeroPanel) => void] {
  const [state, setState] = useState<{ seriesId: number; chosen: HomeHeroPanel | null }>({ seriesId, chosen: null })
  const current = state.seriesId === seriesId ? state : { seriesId, chosen: null }
  if (current !== state) setState(current)
  const setPanel = useCallback(
    (panel: HomeHeroPanel) => { setState({ seriesId, chosen: panel }); writeStored(HOME_KEY(seriesId), panel) },
    [seriesId],
  )
  const stored = readStored(HOME_KEY(seriesId), HOME_PANELS, 'none')
  return [current.chosen ?? (mature && stored === 'pages' ? 'none' : stored), setPanel]
}

export function isMatureRating(rating: string | null | undefined): boolean { const r = rating?.toLowerCase(); return r === 'erotica' || r === 'pornographic' }

export function chapterShare(data: LastPagesDto): string {
  const share = data.pageCount > 0 ? (data.page + data.offset) / data.pageCount : 0
  return formatPercent(Math.min(0.99, Math.max(0.01, share)))
}
