const COVER_URL = /^(\/api\/v1\/mediacover\/\d+\/)cover\.jpg(\?.*)?$/
const MANGABAKA_IMGPROXY = /^(https:\/\/cdn\.mangabaka\.dev\/imgproxy\/plain\/)(x\d+@[123])(\/[A-Za-z0-9_-]+)$/

export function coverSrcSet(url: string): string | undefined {
  const m = COVER_URL.exec(url)
  if (!m) return undefined
  const query = m[2] ?? ''
  return `${m[1]}cover-sm.jpg${query} 240w, ${url} 400w`
}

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

export function preferWebpCover(url: string | null | undefined): string | null {
  if (!url) return null
  if (MANGABAKA_IMGPROXY.test(url)) return `${url}.webp`
  return url
}
const MANGABAKA_IMGPROXY_X1 = 'https://cdn.mangabaka.dev/imgproxy/plain/x250@1/'
const MANGABAKA_IMGPROXY_X2 = 'https://cdn.mangabaka.dev/imgproxy/plain/x250@2/'

export function thumbHiDpiOf(thumbUrl: string | null | undefined, thumbUrlHiDpi?: string | null): string | null {
  if (thumbUrlHiDpi) return thumbUrlHiDpi
  if (!thumbUrl) return null
  if (thumbUrl.startsWith(MANGABAKA_IMGPROXY_X1)) { return `${MANGABAKA_IMGPROXY_X2}${thumbUrl.slice(MANGABAKA_IMGPROXY_X1.length)}` }
  return null
}
export interface CoverSourceItem { coverUrl?: string | null; thumbUrl?: string | null; thumbUrlHiDpi?: string | null; thumbHash?: string | null }
type RecommendationCoverProps =  { src: string; srcSet?: string }
const coverPropsCache = new WeakMap<CoverSourceItem, RecommendationCoverProps | null>()

export function recommendationCoverProps(item: CoverSourceItem): RecommendationCoverProps | null {
  const cached = coverPropsCache.get(item)
  if (cached !== undefined) return cached
  const lo = preferWebpCover(item.thumbUrl)
  const hi = preferWebpCover(thumbHiDpiOf(item.thumbUrl, item.thumbUrlHiDpi))
  const fallback = preferWebpCover(item.coverUrl)
  const src = lo ?? hi ?? fallback
  const result = !src ? null : lo && hi && lo !== hi ? { src: lo, srcSet: `${lo} 1x, ${hi} 2x` } : { src }
  coverPropsCache.set(item, result)
  return result
}

export function heroCoverUrl(item: CoverSourceItem): string | null {
  return preferWebpCover(thumbHiDpiOf(item.thumbUrl, item.thumbUrlHiDpi)) ?? preferWebpCover(item.coverUrl) ?? preferWebpCover(item.thumbUrl)
}
export const COVER_CARD_SIZES = '180px'
export const RAIL_CARD_SIZES = '(max-width: 47.9375em) 188px, 150px'
