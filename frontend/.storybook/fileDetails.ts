import { expect, waitFor, within } from 'storybook/test'

type Click = { click: (el: Element) => Promise<void> }

const FILE_DETAILS = '[aria-label="File details"]'
const pane = (canvasElement: HTMLElement) => canvasElement.ownerDocument.querySelector<HTMLElement>(FILE_DETAILS)

/** The details of a file, beside the list or in a drawer, once they are loaded. */
export async function fileDetails(canvasElement: HTMLElement) {
  await waitFor(() => {
    const found = pane(canvasElement)
    if (!found || found.querySelector('.detail-pane-scroll[aria-busy]')) throw new Error('The details are still loading')
  })
  return within(pane(canvasElement)!)
}

/** Presses the row at this place in the list of files. */
export async function openRow(canvasElement: HTMLElement, userEvent: Click, place: number) {
  const row = await waitFor(() => {
    const found = canvasElement.querySelectorAll('[data-list-row]')[place]
    if (!found) throw new Error(`The list has no row ${place}`)
    return found
  })
  await userEvent.click(row)
  return fileDetails(canvasElement)
}

/** Opens the menu with the rest of a file's actions. Its items stand outside the panel. */
export async function moreFileActions(canvasElement: HTMLElement, userEvent: Click) {
  const details = await fileDetails(canvasElement)
  await userEvent.click(details.getByRole('button', { name: 'More actions' }))
  return within(await within(canvasElement.ownerDocument.body).findByRole('menu'))
}

export const detailsClosed = (canvasElement: HTMLElement) => waitFor(() => expect(pane(canvasElement)).toBeNull())

/** Its place in the list, as the foot says it: "2 of 228". */
export const expectPlace = (canvasElement: HTMLElement, text: string) =>
  waitFor(() => expect(pane(canvasElement)?.querySelector('.detail-pane-foot-at')?.textContent).toBe(text))
