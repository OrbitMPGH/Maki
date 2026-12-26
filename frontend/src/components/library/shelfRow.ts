/**
 * The menu of a saved filter, opened from elsewhere on the page: brings its shelf into view, puts the
 * focus there and opens the menu a right click on it opens.
 */
export function openShelfMenu(row: HTMLElement | null, id: number) {
  const button = row?.querySelector<HTMLElement>(`[data-shelf="saved:${id}"]`)
  if (!button) return
  button.focus({ preventScroll: true })
  revealShelf(button, 'instant')
  const box = button.getBoundingClientRect()
  // Inside the shelf: a menu that belongs to a point on the edge of the scrolling row counts as out of view.
  const [clientX, clientY] = [box.left + box.width / 2, box.top + box.height / 2]
  button.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX, clientY }))
}

/** Scrolls the row sideways until the shelf is in it. The page itself stays. */
export function revealShelf(shelf: HTMLElement, behavior: ScrollBehavior) {
  const scroller = shelf.closest<HTMLElement>('.library-shelves-scroll')
  if (!scroller || scroller.scrollWidth <= scroller.clientWidth) return
  const box = scroller.getBoundingClientRect()
  // The whole shelf, with the menu button behind the open one, clear of the faded edges.
  const item = (shelf.closest<HTMLElement>('.library-shelf') ?? shelf).getBoundingClientRect()
  const pad = 56
  const by = item.left < box.left + pad ? item.left - box.left - pad : item.right > box.right - pad ? item.right - box.right + pad : 0
  if (by !== 0) scroller.scrollBy({ left: by, behavior })
}
