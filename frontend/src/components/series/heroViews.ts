import { useCallback, useEffect, useState } from 'react'
import type { LastPagesDto } from '../../api/reader'
import { formatPercent } from '../../format'
import { readStored, writeStored } from '../ui/viewPrefs'

/**
 * What the series page band and Home's Continue reading card have open, remembered per browser the
 * way the grid/list choice is (`viewPrefs`). Map or Bars is one choice for every series; Last pages
 * and Home's panel are remembered per series.
 */

const MAP_KEY = 'hero-progress-view'
const PAGES_KEY = (seriesId: number) => `hero-last-pages-${seriesId}`
const HINT_KEY = (seriesId: number) => `hero-last-pages-seen-${seriesId}`
const HOME_KEY = (seriesId: number) => `home-hero-panel-${seriesId}`

/** A change in one hook reaches the others on the page, so a remount never shows a stale choice. */
const MAP_EVENT = 'maki:hero-progress-view'

export function useChapterMapOpen(): [boolean, (open: boolean) => void] {
  const [open, setOpenState] = useState(() => readStored(MAP_KEY, ['map', 'bars'] as const, 'bars') === 'map')
  useEffect(() => {
    const sync = () => setOpenState(readStored(MAP_KEY, ['map', 'bars'] as const, 'bars') === 'map')
    window.addEventListener(MAP_EVENT, sync)
    return () => window.removeEventListener(MAP_EVENT, sync)
  }, [])
  const setOpen = useCallback((next: boolean) => {
    setOpenState(next)
    writeStored(MAP_KEY, next ? 'map' : 'bars')
    window.dispatchEvent(new Event(MAP_EVENT))
  }, [])
  return [open, setOpen]
}

/**
 * Whether the series page's Last pages strip is open for this series. A mature series opens closed
 * whatever was remembered; applied on every render, since the rating can arrive after the first.
 */
export function useLastPagesOpen(seriesId: number, mature: boolean): [boolean, (open: boolean) => void] {
  const stored = () => readStored(PAGES_KEY(seriesId), ['1', '0'] as const, '0') === '1'
  // `chosen` is set once the strip is opened or closed on this visit, and then wins.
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

/** True until Last pages has been opened once on this series: the segment carries a dot until then. */
export function lastPagesHintDue(seriesId: number): boolean {
  return readStored(HINT_KEY(seriesId), ['1', '0'] as const, '0') !== '1'
}

export type HomeHeroPanel = 'none' | 'pages' | 'map'
const HOME_PANELS = ['none', 'pages', 'map'] as const

/** Which panel Home's Continue reading card has open for this series. A mature series never reopens on its pages. */
export function useHomeHeroPanel(seriesId: number, mature: boolean): [HomeHeroPanel, (panel: HomeHeroPanel) => void] {
  const [state, setState] = useState<{ seriesId: number; chosen: HomeHeroPanel | null }>({ seriesId, chosen: null })
  const current = state.seriesId === seriesId ? state : { seriesId, chosen: null }
  if (current !== state) setState(current)
  const setPanel = useCallback(
    (panel: HomeHeroPanel) => {
      setState({ seriesId, chosen: panel })
      writeStored(HOME_KEY(seriesId), panel)
    },
    [seriesId],
  )
  const stored = readStored(HOME_KEY(seriesId), HOME_PANELS, 'none')
  return [current.chosen ?? (mature && stored === 'pages' ? 'none' : stored), setPanel]
}

/** Erotica and pornographic series show their pages blurred until revealed, and Last pages opens closed. */
export function isMatureRating(rating: string | null | undefined): boolean {
  const r = rating?.toLowerCase()
  return r === 'erotica' || r === 'pornographic'
}

/** How far into the chapter you stopped, counting each page as one step as the reader's rail does. */
export function chapterShare(data: LastPagesDto): string {
  const share = data.pageCount > 0 ? (data.page + data.offset) / data.pageCount : 0
  return formatPercent(Math.min(0.99, Math.max(0.01, share)))
}
