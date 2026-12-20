const OVERLAY = '[role="dialog"], [role="alertdialog"], [role="menu"], [role="listbox"], .mantine-Popover-dropdown, [data-portal]'

export function isInsideOverlay(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) return false
  if (!target.isConnected) return true
  return target.closest(OVERLAY) !== null
}
const BESIDE = '.reader-settings, .notes-surface'

export function overlayOpen(): boolean {
  for (const dialog of document.querySelectorAll('[role="dialog"], [role="alertdialog"]')) { if (dialog.closest(BESIDE) === null && dialog.getClientRects().length > 0) return true }
  return false
}
