import type { KeyboardEvent, MouseEvent } from 'react'

type PressEvent = MouseEvent<HTMLElement> | KeyboardEvent<HTMLElement>

export function onPressKey(onPress: (event: KeyboardEvent<HTMLElement>) => void) {
  return (event: KeyboardEvent<HTMLElement>) => {
    if (event.target !== event.currentTarget || event.repeat) return
    if (event.key !== 'Enter' && event.key !== ' ') return
    event.preventDefault()
    onPress(event)
  }
}

export function pressable(onPress: (event: PressEvent) => void, { role = true } = {}) {
  return { role: role ? ('button' as const) : undefined, tabIndex: 0, onClick: onPress, onKeyDown: onPressKey(onPress) }
}
