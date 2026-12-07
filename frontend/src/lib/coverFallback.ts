/**
 * A cover that fails to load is retried, then becomes a tinted tile instead of the browser's
 * broken-image icon.
 *
 * One capture-phase listener for the whole document rather than an `onError` on every `<img>`:
 * there are dozens of cover sites, and the usual reason a local one fails is the server going away,
 * when every one of them fails at once. The tile is the sign-in band's own shape (a brand gradient
 * into the page ground, its strength picked per cover so a grid of them is not one flat block).
 *
 * Remote covers fail for a while and then work. MangaBaka's imgproxy renders an uncached cover in
 * about half a second, one at a time, so a Discover page asking for a few hundred at once leaves the
 * tail of the queue past Cloudflare's 100 s origin timeout. Those are asked for again after a pause,
 * spread out so they do not arrive as a second burst. A WebP that still fails is tried once in the
 * source format.
 *
 * React leaves `src` alone until the prop itself changes, so the swap holds; a new URL for the
 * same element loads normally and goes through the same steps if it too fails. Images that handle
 * their own failure (reader pages, the sign-in mosaic) opt out with `data-no-cover-fallback`.
 *
 * Imported for its side effect in main.tsx.
 */

const RETRY_DELAYS_MS = [3_000, 20_000]
const IMGPROXY = 'https://cdn.mangabaka.dev/imgproxy/plain/'
const BLANK = 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7'
const SHADES = [14, 22, 30, 38, 46, 54]

function shadeFor(src: string): number {
  let hash = 0
  for (let i = 0; i < src.length; i++) hash = (hash * 31 + src.charCodeAt(i)) | 0
  return SHADES[Math.abs(hash) % SHADES.length]
}

function tile(src: string): string {
  const root = getComputedStyle(document.documentElement)
  const brand = root.getPropertyValue('--brand').trim() || '#ee7fa4'
  const ground = root.getPropertyValue('--app-bg').trim() || '#0b0d13'
  const shade = shadeFor(src) / 100
  const svg =
    `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 2 3" preserveAspectRatio="none">` +
    `<defs><linearGradient id="g" x1="0.35" y1="0" x2="0.65" y2="1">` +
    `<stop offset="0" style="stop-color:${brand};stop-opacity:${shade}"/>` +
    `<stop offset="1" style="stop-color:${brand};stop-opacity:${shade / 3}"/>` +
    `</linearGradient></defs>` +
    `<rect width="2" height="3" style="fill:${ground}"/><rect width="2" height="3" fill="url(#g)"/></svg>`
  return `data:image/svg+xml,${encodeURIComponent(svg)}`
}

/** The ThumbHash placeholder `thumbHashStyle` painted behind the image, if any. */
function thumbHashOf(img: HTMLImageElement): string | null {
  const m = /url\(["']?(data:image\/png;base64,[^"')]+)["']?\)/.exec(img.style.backgroundImage)
  return m ? m[1] : null
}

function isRemote(url: string): boolean {
  try {
    return new URL(url, location.href).origin !== location.origin
  } catch {
    return false
  }
}

function load(img: HTMLImageElement, url: string): void {
  img.removeAttribute('srcset')
  img.src = url
}

/**
 * Schedules another try of a remote cover; false once its retries are spent. Meanwhile the image
 * shows its ThumbHash (or nothing over the poster ground) rather than the broken-image icon.
 */
function retry(img: HTMLImageElement, failed: string): boolean {
  if (!isRemote(failed)) return false
  const attempt = img.dataset.coverRetryOf === failed ? Number(img.dataset.coverRetries ?? 0) : 0
  if (attempt >= RETRY_DELAYS_MS.length) return false
  img.dataset.coverRetryOf = failed
  img.dataset.coverRetries = String(attempt + 1)
  load(img, thumbHashOf(img) ?? BLANK)
  const waiting = img.src
  const delay = RETRY_DELAYS_MS[attempt] * (1 + Math.random() * 0.5)
  window.setTimeout(() => {
    if (!img.isConnected || img.src !== waiting) return
    if (img.dataset.fade !== undefined) img.dataset.pending = ''
    load(img, failed)
  }, delay)
  return true
}

document.addEventListener(
  'error',
  (event) => {
    const img = event.target
    if (!(img instanceof HTMLImageElement)) return
    if (img.dataset.noCoverFallback !== undefined || img.src.startsWith('data:')) return
    const failed = img.currentSrc || img.src
    if (retry(img, failed)) return
    if (failed.startsWith(IMGPROXY) && failed.endsWith('.webp')) {
      load(img, failed.slice(0, -'.webp'.length))
      return
    }
    load(img, tile(failed))
  },
  true,
)
