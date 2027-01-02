import { createContext, useContext, useEffect } from 'react'

/** How a window was asked to close. Its own Cancel and Save never come through here. */
export type CloseReason = 'swipe' | 'outside' | 'escape' | 'back' | 'button'

const TEXT = 'textarea, input:not([type]), input:is([type="text"], [type="email"], [type="url"], [type="password"], [type="tel"], [type="number"])'
const EDITABLE = '[contenteditable]:not([contenteditable="false"])'
/** A search is not work: `SearchInput` marks its field with the keyboard's search key. */
const EXEMPT = '[type="search"], [enterkeyhint="search"], [role="combobox"], [data-toolbar-search] *, [data-no-guard] *, [data-no-guard]'

/** Whether an element takes typed text at all, a search included. */
export const isTextField = (el: Element | null): el is HTMLElement =>
  el instanceof HTMLElement && (el.matches(TEXT) || el.matches(EDITABLE) || el.matches('input[type="search"]'))

function counts(el: HTMLElement): boolean {
  if (!el.matches(TEXT) && !el.matches(EDITABLE)) return false
  if (el.matches(EXEMPT)) return false
  return !(el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) || !(el.disabled || el.readOnly)
}

const textOf = (el: HTMLElement) =>
  el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement ? el.value : (el.textContent ?? '')

/** Per window, what each field held when it was first focused. */
const held = new WeakMap<HTMLElement, Map<HTMLElement, string>>()

/** Marks an element that tracks its own, so the window around it asks for that text too. */
const TRACKS = 'data-tracks-typing'

/** Remembers what each text field held when it was first focused. Attach once to the content. */
export function trackTyping(content: HTMLElement): () => void {
  const fields = new Map<HTMLElement, string>()
  held.set(content, fields)
  content.setAttribute(TRACKS, '')
  const onFocus = (event: FocusEvent) => {
    const el = event.target
    if (el instanceof HTMLElement && !fields.has(el) && counts(el)) fields.set(el, textOf(el))
  }
  content.addEventListener('focusin', onFocus)
  return () => {
    content.removeEventListener('focusin', onFocus)
    if (held.get(content) !== fields) return
    held.delete(content)
    content.removeAttribute(TRACKS)
  }
}

/** Starts over, for a window whose content stays mounted while it is closed. */
export function forgetTyping(content: HTMLElement | null) {
  if (content) held.get(content)?.clear()
}

/** Whether closing would lose typed text. `known` wins when the window tells. */
export function wouldLose(content: HTMLElement | null, known: boolean | undefined): boolean {
  if (known !== undefined) return known
  if (!content) return false
  for (const tracker of [content, ...content.querySelectorAll<HTMLElement>(`[${TRACKS}]`)]) {
    for (const [el, before] of held.get(tracker) ?? []) {
      if (content.contains(el) && counts(el) && textOf(el) !== before) return true
    }
  }
  return false
}

/** The window around a component: takes a report of unsaved work, and gives back how to withdraw it. */
export const UnsavedContext = createContext<() => () => void>(() => () => {})

/**
 * For a part inside a window whose work the window can't see: picks, or text kept in state after its
 * field is gone. While `unsaved`, closing asks first. Otherwise the text fields decide.
 */
export function useUnsaved(unsaved: boolean) {
  const report = useContext(UnsavedContext)
  useEffect(() => (unsaved ? report() : undefined), [unsaved, report])
}
