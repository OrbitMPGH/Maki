import { useEffect, useState } from 'react'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { colourTargetOf, sameTarget, type PageConversionSettings, type PageTarget } from '../../api/pageConversion'
import { jpegXlSupported, jpegXlSupportedNow } from '../../lib/enhance/jpegXl'

export type ReadingPlace = 'maki' | 'apps' | 'ereaders'
export const READING_PLACES: readonly ReadingPlace[] = ['maki', 'apps', 'ereaders']
export const READING_PLACE_LABELS: Record<ReadingPlace, MessageDescriptor> = {
  maki: msg`Only in Maki`, apps: msg`Also in apps like Mihon`, ereaders: msg`Also in KOReader or on an e-reader`,
}
export type JpegXlGap = 'server' | 'browser' | null
export interface Recommendation { target: PageTarget; line: MessageDescriptor }
export interface Recommendations { grey: Recommendation; colour: Recommendation }

export function recommendationsFor(place: ReadingPlace, gap: JpegXlGap): Recommendations {
  if (place === 'ereaders') {
    const line = msg`Recommended when KOReader or an e-reader reads your library.`
    return { grey: { target: { format: 'webp', stop: 'compact' }, line }, colour: { target: { format: 'webp', stop: 'high' }, line } }
  }
  const grey: Recommendation = { target: { format: 'avif', stop: 'compact' }, line: msg`Recommended for most libraries, with no difference you would notice while reading.`, }
  if (place === 'apps') { return { grey, colour: { target: { format: 'avif', stop: 'high' }, line: msg`Recommended when apps like Mihon read your library.` }, } }
  if (gap === 'server') { return { grey, colour: { target: { format: 'avif', stop: 'high' }, line: msg`Recommended, since this server cannot write JPEG XL.` }, } }
  if (gap === 'browser') { return { grey, colour: { target: { format: 'avif', stop: 'high' }, line: msg`Recommended, since this browser cannot show JPEG XL.` }, } }
  return { grey, colour: { target: { format: 'jxl', stop: 'high' }, line: msg`Recommended if you read in Maki.` } }
}

export function recommendedSettings(place: ReadingPlace, gap: JpegXlGap): Partial<PageConversionSettings> {
  const { grey, colour } = recommendationsFor(place, gap)
  return { format: grey.target.format, stop: grey.target.stop, colourFormat: colour.target.format, colourStop: colour.target.stop }
}

export function matchesPlace(settings: PageConversionSettings, place: ReadingPlace, gap: JpegXlGap): boolean {
  if (!settings.format) return false
  const grey: PageTarget = { format: settings.format, stop: settings.stop }
  const colour = colourTargetOf(settings) ?? grey
  const r = recommendationsFor(place, gap)
  return sameTarget(grey, r.grey.target) && sameTarget(colour, r.colour.target)
}

export function placeOf(settings: PageConversionSettings, gap: JpegXlGap, picked: ReadingPlace | null = null): ReadingPlace | null {
  if (picked && matchesPlace(settings, picked, gap)) return picked
  return READING_PLACES.find((place) => matchesPlace(settings, place, gap)) ?? null
}

export function gapOf(serverAvailable: boolean | undefined, browser: boolean | null): JpegXlGap {
  if (serverAvailable === false) return 'server'
  return browser === false ? 'browser' : null
}

export function useJpegXlGap(serverAvailable: boolean | undefined): JpegXlGap {
  const [browser, setBrowser] = useState<boolean | null>(jpegXlSupportedNow)
  useEffect(() => {
    if (browser !== null) return
    let live = true
    void jpegXlSupported().then((supported) => live && setBrowser(supported))
    return () => { live = false }
  }, [browser])
  return gapOf(serverAvailable, browser)
}
