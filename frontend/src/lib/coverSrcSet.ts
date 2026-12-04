import type { CSSProperties, SyntheticEvent } from 'react'
import { thumbHashStyle } from './thumbhash'

const COVER_URL = /^(\/api\/v1\/mediacover\/\d+\/)cover\.jpg(\?.*)?$/
const MANGABAKA_IMGPROXY = /^(https:\/\/cdn\.mangabaka\.dev\/imgproxy\/plain\/)(x\d+@[123])(\/[A-Za-z0-9_-]+)$/

/** The 240 px and 400 px posters of a library series, or undefined for an external URL. */
export function coverSrcSet(url: string): string | undefined {
  const m = COVER_URL.exec(url)
  if (!m) return undefined
  const query = m[2] ?? ''
  return `${m[1]}cover-sm.jpg${query} 240w, ${url} 400w`
}

/**
 * Rewrites a local 400 px poster to its 240 px sibling, and turns an unsigned MangaBaka imgproxy
 * URL into its 1x WebP form for small thumbnails and blurred backdrops.
 */
export function smallCoverUrl(url: string | null | undefined): string | undefined {
  if (!url) return undefined
  const local = COVER_URL.exec(url)
  if (local) return `${local[1]}cover-sm.jpg${local[2] ?? ''}`
  const mb = MANGABAKA_IMGPROXY.exec(url)
  if (mb) {
    const preset = mb[2].replace(/@[23]$/, '@1')
    return `${mb[1]}${preset}${mb[3]}.webp`
  }
  return url
}

/** Requests WebP from MangaBaka's unsigned imgproxy (5-20x smaller than raw PNGs), leaving other URLs untouched. */
export function preferWebpCover(url: string | null | undefined): string | null {
  if (!url) return null
  if (MANGABAKA_IMGPROXY.test(url)) return `${url}.webp`
  return url
}

const MANGABAKA_IMGPROXY_X1 = 'https://cdn.mangabaka.dev/imgproxy/plain/x250@1/'
const MANGABAKA_IMGPROXY_X2 = 'https://cdn.mangabaka.dev/imgproxy/plain/x250@2/'

/** Derives the 2x imgproxy URL from `thumbUrl` when the API omits redundant `thumbUrlHiDpi`. */
export function thumbHiDpiOf(
  thumbUrl: string | null | undefined,
  thumbUrlHiDpi?: string | null,
): string | null {
  if (thumbUrlHiDpi) return thumbUrlHiDpi
  if (!thumbUrl) return null
  if (thumbUrl.startsWith(MANGABAKA_IMGPROXY_X1)) {
    return `${MANGABAKA_IMGPROXY_X2}${thumbUrl.slice(MANGABAKA_IMGPROXY_X1.length)}`
  }
  return null
}

/** Falls back to the un-suffixed imgproxy URL once if `.webp` ever fails to load. */
export function fallbackCoverOnError(e: SyntheticEvent<HTMLImageElement>): void {
  const img = e.currentTarget
  const src = img.currentSrc || img.src
  if (img.dataset.webpFallback === src) return
  if (src.startsWith('https://cdn.mangabaka.dev/imgproxy/plain/') && src.endsWith('.webp')) {
    img.dataset.webpFallback = src
    img.removeAttribute('srcset')
    img.src = src.slice(0, -5)
  }
}

export interface CoverSourceItem {
  coverUrl?: string | null
  thumbUrl?: string | null
  thumbUrlHiDpi?: string | null
  thumbHash?: string | null
}

/**
 * Responsive cover props (`src`, `srcSet`, `onError`, and the ThumbHash placeholder as `style`) for
 * Discover/recommendation cards. Uses MangaBaka's 1x preset (`x250@1.webp`) on 1x screens and 2x
 * (`x250@2.webp`) on HiDPI screens.
 */
export function recommendationCoverProps(
  item: CoverSourceItem,
  _sizes?: string,
): {
  src: string
  srcSet?: string
  style?: CSSProperties
  onError: (e: SyntheticEvent<HTMLImageElement>) => void
} | null {
  const lo = preferWebpCover(item.thumbUrl)
  const hi = preferWebpCover(thumbHiDpiOf(item.thumbUrl, item.thumbUrlHiDpi))
  const fallback = preferWebpCover(item.coverUrl)
  const src = lo ?? hi ?? fallback
  if (!src) return null
  const style = thumbHashStyle(item.thumbHash)
  if (lo && hi && lo !== hi) {
    return { src: lo, srcSet: `${lo} 1x, ${hi} 2x`, style, onError: fallbackCoverOnError }
  }
  return { src, style, onError: fallbackCoverOnError }
}

/** Full-resolution poster for hero/detail views (334w WebP or raw cover), falling back cleanly. */
export function heroCoverUrl(item: CoverSourceItem): string | null {
  return preferWebpCover(thumbHiDpiOf(item.thumbUrl, item.thumbUrlHiDpi)) ?? preferWebpCover(item.coverUrl) ?? preferWebpCover(item.thumbUrl)
}

export const COVER_CARD_SIZES = '180px'

/** Home's rails: `.discover-rail-item` is 150 px (132 px in the Continue tray), up to 188 px on a phone. */
export const RAIL_CARD_SIZES = '(max-width: 47.9375em) 188px, 150px'
