// Menus, listboxes and popovers too, for the ones rendered in place rather than in a portal.
const OVERLAY =
  '[role="dialog"], [role="alertdialog"], [role="menu"], [role="listbox"], .mantine-Popover-dropdown, [data-portal]'

/**
 * A key pressed inside a dialog, popover or other portal over the reader belongs to it, not to the
 * page behind. Mantine closes those on Escape in a capture handler without stopping the key, so when
 * it reaches the reader the overlay may already have unmounted and taken the focused element with it.
 */
export function isInsideOverlay(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) return false
  if (!target.isConnected) return true
  return target.closest(OVERLAY) !== null
}
