import { useEffect, useRef } from 'react'

/** Sent on `document` with a setting id as its detail just before Settings scrolls to that setting. */
export const SETTINGS_TARGET_EVENT = 'maki:settings-target'

/** The last target, kept for cards and pages that aren't drawn yet, until the reader does something else. */
let waiting: { id: string; onLate?: () => void } | null = null
const INPUT = ['pointerdown', 'keydown', 'wheel', 'touchmove'] as const

export function forgetSettingsTarget() {
  waiting = null
  for (const type of INPUT) window.removeEventListener(type, forgetSettingsTarget, { capture: true })
}

/**
 * Opens whatever holds the setting. One that is drawn later (its tab or its values still load) opens when it
 * is there, and `onLate` runs after it did, so the page can scroll to it again.
 */
export function announceSettingsTarget(id: string, onLate?: () => void) {
  forgetSettingsTarget()
  waiting = { id, onLate }
  for (const type of INPUT) window.addEventListener(type, forgetSettingsTarget, { capture: true, passive: true })
  document.dispatchEvent(new CustomEvent(SETTINGS_TARGET_EVENT, { detail: id }))
}

/** `claim` opens what holds this setting and answers whether it did. */
export function useSettingsTarget(claim: (id: string) => boolean) {
  const latest = useRef(claim)
  latest.current = claim
  useEffect(() => {
    const listener = (event: Event) => {
      latest.current((event as CustomEvent<string>).detail)
    }
    document.addEventListener(SETTINGS_TARGET_EVENT, listener)
    if (waiting && latest.current(waiting.id)) waiting.onLate?.()
    return () => document.removeEventListener(SETTINGS_TARGET_EVENT, listener)
  }, [])
}

export interface DrillTargets<P extends string = string> {
  /** Setting ids anchored on the drill's first page. A deep link to one goes back there first. */
  targets?: string[]
  onTarget?: () => void
  /** Setting ids that stand on another page of the drill, and which. A deep link to one opens it. */
  targetPages?: Partial<Record<string, P>>
  onTargetPage?: (page: P) => void
}

export function useDrillTargets<P extends string>(
  page: P,
  { targets, onTarget, targetPages, onTargetPage }: DrillTargets<P>,
  /** In a group: the card's other settings, which stand on its first page too. */
  others?: { owns: (id: string) => boolean; toFirst: () => void },
) {
  useSettingsTarget((id) => {
    const inner = targetPages?.[id]
    if (inner !== undefined && onTargetPage) {
      if (inner !== page) onTargetPage(inner)
      return true
    }
    if (targets?.includes(id)) {
      onTarget?.()
      return true
    }
    if (!others?.owns(id)) return false
    others.toFirst()
    return true
  })
}

const SECTION_EVENT = 'maki:settings-section'

/** Closes the page that is open in a group, so its rows show. For a link to the group itself. */
export function showSettingsSection(section: string) {
  document.dispatchEvent(new CustomEvent(SECTION_EVENT, { detail: section }))
}

export function useSettingsSectionShown(section: string, onShow: () => void) {
  const latest = useRef(onShow)
  latest.current = onShow
  useEffect(() => {
    const listener = (event: Event) => {
      if ((event as CustomEvent<string>).detail === section) latest.current()
    }
    document.addEventListener(SECTION_EVENT, listener)
    return () => document.removeEventListener(SECTION_EVENT, listener)
  }, [section])
}

/**
 * The element a link to a setting lands on: its own anchor, or its card's for one inside an editor or a row
 * (`within`). Never one in a page that is closed or on its way out.
 */
export function settingAnchor(id: string, within?: string): HTMLElement | null {
  // Compared here, not in the selector: the id comes from the address and can hold anything.
  const find = (of: string) =>
    [...document.querySelectorAll<HTMLElement>('[id^="setting-"]')].filter((el) => el.id === `setting-${of}`)
  const shown = (el: HTMLElement) => el.closest('[hidden], [inert]') === null
  const own = find(id)
  const card = within ? find(within) : []
  return own.find(shown) ?? card.find(shown) ?? own[0] ?? card[0] ?? null
}
