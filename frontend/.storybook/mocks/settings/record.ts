import { http, HttpResponse, type JsonBodyType } from 'msw'
import { expect, waitFor, within } from 'storybook/test'
import { api } from '../api'

/**
 * A settings record that keeps what it is sent, and every body it was sent. Seed it with values that
 * differ from the defaults: a save that loses a field then shows in the body.
 */
export function storedRecord<T extends object>(
  path: string,
  seed: T,
  /** For a record that is read inside a bigger answer, from another address. */
  { readPath = path, answer = (stored: T): JsonBodyType => stored as JsonBodyType }: { readPath?: string; answer?: (stored: T) => JsonBodyType } = {},
) {
  let stored = seed
  const sent: unknown[] = []
  return {
    seed,
    sent,
    reset: () => {
      stored = seed
      sent.length = 0
    },
    handlers: [
      http.get(api(readPath), () => HttpResponse.json(answer(stored))),
      http.put(api(path), async ({ request }) => {
        const body = (await request.json()) as Partial<T>
        sent.push(body)
        stored = { ...stored, ...body }
        return HttpResponse.json(answer(stored))
      }),
    ],
  }
}

type Sent = Pick<ReturnType<typeof storedRecord>, 'sent' | 'seed'>
type Canvas = ReturnType<typeof within>
type User = { click: (element: Element) => Promise<void> }

/** After one change: the whole record went out with only `changed` different, and Undo sends the old one. */
export async function expectSaveAndUndo({ sent, seed }: Sent, changed: object, canvas: Canvas, userEvent: User) {
  await waitFor(() => expect(sent).toEqual([{ ...seed, ...changed }]))
  await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
  await waitFor(() => expect(sent).toHaveLength(2))
  await expect(sent[1]).toEqual(seed)
}
