import { useLayoutEffect, useState, useSyncExternalStore } from 'react'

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

export const phoneSheetOpen = () => sheets.length > 0

/**
 * Whether a phone's sheet lies over this component. One that `answers` something in the sheet it came up with
 * is only behind the sheets that open after it.
 */
export function useBehindPhoneSheet(answers = false): boolean {
  const [since] = useState(() => (answers ? last : 0))
  const behind = () => sheets.some((sheet) => sheet > since)
  return useSyncExternalStore(subscribe, behind, behind)
}
