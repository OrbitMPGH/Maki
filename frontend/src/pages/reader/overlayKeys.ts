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

/** The reader's own panels, which sit beside the page and leave it the keys: its settings and the notes. */
const BESIDE = '.reader-settings, .notes-surface'

/**
 * Whether a dialog other than the reader's own panels is open over the page, wherever focus is. A
 * control the dialog unmounts once used (a category picked in the rating breakdown, its Use button)
 * leaves focus on the body while the dialog stays open.
 */
export function overlayOpen(): boolean {
  for (const dialog of document.querySelectorAll('[role="dialog"], [role="alertdialog"]')) {
    if (dialog.closest(BESIDE) === null && dialog.getClientRects().length > 0) return true
  }
  return false
}

/**
 * What Escape closes, one press at a time, once no panel or dialog is left to take it: the page strip,
 * then the bars, then the missing-chapter card opened from the toolbar, and only then the reader. The
 * strip is drawn with the bars, so one left open behind hidden bars does not count.
 */
export function escapeStep(open: { bars: boolean; strip: boolean; earlyEnd: boolean }): 'strip' | 'bars' | 'end' | 'reader' {
  if (open.bars) return open.strip ? 'strip' : 'bars'
  return open.earlyEnd ? 'end' : 'reader'
}
