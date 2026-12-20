function detectInnerScroll(): boolean {
  if ((navigator as Navigator & { standalone?: boolean }).standalone === true) return true
  try { return localStorage.getItem('inner-scroll') === '1' } catch { return false }
}
const inner = detectInnerScroll()
if (inner) document.documentElement.dataset.scroll = 'inner'

export function pageScroller(): HTMLElement | null { return inner ? document.getElementById('main') : null }

export function pageScrollTop(): number { return pageScroller()?.scrollTop ?? window.scrollY }

export function pageViewportHeight(): number { return pageScroller()?.clientHeight ?? window.innerHeight }

export function scrollPageTo(top: number): void {
  const el = pageScroller()
  if (el) el.scrollTo(0, top)
  else window.scrollTo(0, top)
}

export function onPageScroll(listener: () => void): () => void {
  const handler = (e: Event) => {
    const el = pageScroller()
    if (el ? e.target === el : e.target === document) listener()
  }
  window.addEventListener('scroll', handler, { capture: true, passive: true })
  return () => window.removeEventListener('scroll', handler, { capture: true })
}
