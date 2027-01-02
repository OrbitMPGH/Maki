/** An open window or menu: Escape is for that one. */
export const OVERLAYS = '[role="dialog"], [role="menu"], [role="listbox"], .mantine-Popover-dropdown'
/** Where Escape belongs to the text. A tick box is an input too, but has no use for the key. */
export const TEXT_FIELDS =
  'input:not([type="checkbox"], [type="radio"]), textarea, select, [contenteditable="true"]'
