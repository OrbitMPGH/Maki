import { useLayoutEffect, useSyncExternalStore } from 'react'

/** The sheets open on this phone, each by the number it got when it opened. */
let sheets: number[] = []
let last = 0
const listeners = new Set<() => void>()

function change(next: number[]) {
  sheets = next
  for (const listener of listeners) listener()
}

const subscribe = (listener: () => void) => {
  listeners.add(listener)
  return () => {
    listeners.delete(listener)
  }
}

/** This component is a sheet that is up on a phone: a window, a drawer or a menu. */
export function usePhoneSheet(open: boolean): void {
  useLayoutEffect(() => {
    if (!open) return
    const own = ++last
    change([...sheets, own])
    return () => change(sheets.filter((sheet) => sheet !== own))
  }, [open])
}

/** The number of the newest sheet so far. */
export const lastPhoneSheet = () => last

/** Whether a sheet is open, of those up to this number. */
export const phoneSheetOpen = (upTo = last) => sheets.some((sheet) => sheet <= upTo)

/**
 * Whether a phone's sheet lies over this component. One that answers something in a sheet is only behind the
 * sheets that opened `since` that one.
 */
export function useBehindPhoneSheet(since = 0): boolean {
  const behind = () => sheets.some((sheet) => sheet > since)
  return useSyncExternalStore(subscribe, behind, behind)
}
