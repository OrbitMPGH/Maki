import { useLayoutEffect, useSyncExternalStore, type RefObject } from 'react'

/** Pixels from the top of the window to where this page's content can be read (`--page-top-edge`). */
export function pageTopEdge(el: Element): number {
  return parseFloat(getComputedStyle(el).getPropertyValue('--page-top-edge')) || 0
}

/** Pixels at the bottom of the window that are covered, for an element with `useBottomEdgeReader`. */
export function pageBottomEdge(reader: Element): number {
  const style = getComputedStyle(reader)
  const of = (name: string) => parseFloat(style.getPropertyValue(name)) || 0
  return Math.max(of('--phone-bar-h'), of('--page-bottom-edge'))
}

/**
 * What comes and goes at the bottom of the window. The phone bar isn't one: it is always there on a
 * phone, so its height is a fixed number in CSS (`--phone-bar-h`).
 */
export type BottomEdgeOwner = 'selection-bar' | 'last-chapter'

const owners = new Map<BottomEdgeOwner, { height: number; page: boolean }>()
/** Elements that keep clear of the tallest owner. `<main>` isn't among them: it follows its own number. */
const readers = new Set<HTMLElement>()
const listeners = new Set<() => void>()
let edge = 0
let pageEdge = 0
let phoneBar: 'none' | 'bar' | 'menu' = 'none'
let covers = 0

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => {
    listeners.delete(listener)
  }
}

function notify() {
  for (const listener of listeners) listener()
}

/** On the element, not in a stylesheet: a changed one restyles the whole page in Safari. */
function write(el: HTMLElement, height: number) {
  if (height) el.style.setProperty('--page-bottom-edge', `${height}px`)
  else el.style.removeProperty('--page-bottom-edge')
}

function report(owner: BottomEdgeOwner, height: number, page: boolean) {
  const before = owners.get(owner)
  if ((before?.height ?? 0) === height && (!before || before.page === page)) return
  if (height > 0) owners.set(owner, { height, page })
  else owners.delete(owner)

  const all = [...owners.values()]
  const tallest = Math.max(0, ...all.map((o) => o.height))
  const tallestOnPage = Math.max(0, ...all.filter((o) => o.page).map((o) => o.height))
  if (tallest !== edge) {
    edge = tallest
    for (const el of readers) write(el, edge)
  }
  if (tallestOnPage !== pageEdge) {
    pageEdge = tallestOnPage
    const main = document.querySelector<HTMLElement>('.mantine-AppShell-main')
    if (main) write(main, pageEdge)
  }
  notify()
}

/**
 * Tells the page how much of the window's bottom this fixed element covers: from the window's edge to
 * the element's top, with whatever stands below it. It counts while the component is mounted and its
 * page is visible. With several owners the tallest counts, not the sum. `page: false` leaves the
 * page's own padding alone, for something that comes and goes while the page scrolls.
 */
export function useBottomEdge(
  owner: BottomEdgeOwner,
  ref: RefObject<HTMLElement | null>,
  { page = true }: { page?: boolean } = {},
): void {
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    // Its place in the layout, not its box on screen, which is still further down while it slides in.
    const measure = () => {
      const height = el.offsetHeight
      report(owner, height && Math.ceil(height + (parseFloat(getComputedStyle(el).bottom) || 0)), page)
    }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(el)
    // Turning a phone changes the safe area, which moves the element without resizing it.
    window.addEventListener('resize', measure)
    return () => {
      observer.disconnect()
      window.removeEventListener('resize', measure)
      report(owner, 0, page)
    }
  }, [owner, ref, page])
}

/**
 * Writes `--page-bottom-edge` on this element, now and on every change. For whatever floats at the
 * bottom of a page (`.above-bottom-edge`, the dice). The property doesn't inherit, so only the
 * element itself can read it.
 */
export function useBottomEdgeReader(ref: RefObject<HTMLElement | null>): void {
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    readers.add(el)
    write(el, edge)
    return () => {
      readers.delete(el)
      write(el, 0)
    }
  }, [ref])
}

/** Whether this owner stands there now. */
export function useBottomEdgeOwner(owner: BottomEdgeOwner): boolean {
  const here = () => owners.has(owner)
  return useSyncExternalStore(subscribe, here, here)
}

const edgeNow = () => edge

/** The part of the window where a page's content can be read, for an element anywhere in the page. */
export function pageReadable(el: Element): { top: number; bottom: number } {
  const phoneBarHeight = parseFloat(getComputedStyle(el).getPropertyValue('--phone-bar-h')) || 0
  return { top: pageTopEdge(el), bottom: window.innerHeight - Math.max(phoneBarHeight, edge) }
}

/** The same height as a number, for the toasts, which take a string. */
export function useBottomEdgePx(): number {
  return useSyncExternalStore(subscribe, edgeNow, edgeNow)
}

/**
 * The phone bar says that it is there, and whether its Menu sheet is open. `data-phone-bar` on `<html>`
 * is for the page's `scroll-padding-bottom`: signing in and the reader have the same width and no bar.
 */
export function usePhoneBarHere(menuOpen: boolean): void {
  useLayoutEffect(() => {
    document.documentElement.setAttribute('data-phone-bar', '')
    return () => document.documentElement.removeAttribute('data-phone-bar')
  }, [])
  useLayoutEffect(() => {
    phoneBar = menuOpen ? 'menu' : 'bar'
    notify()
    return () => {
      phoneBar = 'none'
      notify()
    }
  }, [menuOpen])
}

const phoneBarNow = () => phoneBar

/** This component lies over the whole window, its bars included, for as long as it is mounted. */
export function useCoversWindow(): void {
  useLayoutEffect(() => {
    covers++
    notify()
    return () => {
      covers--
      notify()
    }
  }, [])
}

const isCovered = () => covers > 0

/** Something lies over the bars, so what stands above it needs no room for them. */
export function useWindowCovered(): boolean {
  return useSyncExternalStore(subscribe, isCovered, isCovered)
}

/** For what stands outside the shell. `--phone-bar-h` alone says how high the bar is, not that there is one. */
export function usePhoneBar(): 'none' | 'bar' | 'menu' {
  return useSyncExternalStore(subscribe, phoneBarNow, phoneBarNow)
}
