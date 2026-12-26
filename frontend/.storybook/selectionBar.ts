import { expect, waitFor, within } from 'storybook/test'

const page = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

/** The bar of a page with something to pick. It stands in a portal, outside the story's canvas. */
export const selectionBar = (canvasElement: HTMLElement) =>
  page(canvasElement).findByRole('toolbar', { name: /^Selected / })

/** Waits until the bar's count reads `text`: "3 selected, 2 hidden". */
export const expectPicked = async (canvasElement: HTMLElement, text: string) => {
  const bar = await selectionBar(canvasElement)
  await waitFor(() => expect(bar.querySelector('.selection-bar-count')?.textContent).toBe(text))
}

/** Presses an action where the width has put it: in the bar, or in its menu. */
export async function pressInBar(
  canvasElement: HTMLElement,
  userEvent: { click: (el: Element) => Promise<void> },
  name: string | RegExp,
) {
  const bar = within(await selectionBar(canvasElement))
  const button = bar.queryByRole('button', { name })
  if (button) return userEvent.click(button)
  await userEvent.click(bar.getByRole('button', { name: 'More actions' }))
  await userEvent.click(await page(canvasElement).findByRole('menuitem', { name }))
}
