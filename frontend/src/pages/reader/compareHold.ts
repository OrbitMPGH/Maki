import { useEffect, useSyncExternalStore } from 'react'
import { comboFromEvent, useShortcutBindings } from '../../lib/shortcuts'

let held = false
const listeners = new Set<() => void>()

function subscribe(listener: () => void) { listeners.add(listener); return () => listeners.delete(listener) }

export function setCompareHeld(value: boolean) {
  if (held === value) return
  held = value
  for (const listener of listeners) listener()
}

export function useCompareHeld(): boolean { return useSyncExternalStore(subscribe, () => held) }

export function useCompareKey(active: boolean) {
  const keys = useShortcutBindings()['reader.compare']
  useEffect(() => {
    if (!active || keys.length === 0) return
    let heldCode: string | null = null
    const down = (event: KeyboardEvent) => {
      if (event.repeat || event.defaultPrevented) return
      const combo = comboFromEvent(event)
      if (!combo || !keys.includes(combo)) return
      const target = event.target as HTMLElement | null
      if (target && (['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName) || target.isContentEditable)) return
      heldCode = event.code
      setCompareHeld(true)
    }
    const release = () => { heldCode = null; setCompareHeld(false) }
    const up = (event: KeyboardEvent) => {
      if (heldCode === null) return
      if (event.code === heldCode || ['Meta', 'Control', 'Alt'].includes(event.key)) release()
    }
    window.addEventListener('keydown', down)
    window.addEventListener('keyup', up)
    window.addEventListener('blur', release)
    return () => { window.removeEventListener('keydown', down); window.removeEventListener('keyup', up); window.removeEventListener('blur', release); release() }
  }, [active, keys])
}
