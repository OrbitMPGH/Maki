import { onPageScroll } from './pageScroll'

const IDLE_MS = 120
let timer = 0
let main: HTMLElement | null = null

export function isPageScrolling(): boolean { return timer !== 0 }
if (typeof window !== 'undefined') {
  const hover = window.matchMedia('(hover: hover) and (pointer: fine)').matches
  onPageScroll(() => {
    if (timer) window.clearTimeout(timer)
    else if (hover) { main = document.getElementById('main'); main?.setAttribute('data-scrolling', '') }
    timer = window.setTimeout(() => { timer = 0; main?.removeAttribute('data-scrolling'); main = null }, IDLE_MS)
  })
}
