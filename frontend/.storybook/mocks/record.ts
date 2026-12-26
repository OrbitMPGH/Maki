import { http, HttpResponse } from 'msw'
import { expect, waitFor, type within } from 'storybook/test'
import { api, failWith } from './api'

/**
 * A settings record as the server keeps it: GET answers what is stored, PUT replaces it and lands in
 * `sent`. Give it values that differ from every default, or a save that drops a field looks right.
 * Reset it in the story's `beforeEach`.
 */
export function recordServer<T extends object>(
  path: string,
  initial: T,
  /** What the server stores for a body it was sent, where that is not the body itself. */
  store: (body: T, stored: T) => T = (body) => body,
) {
  let stored = initial
  let failing = 0
  const sent: T[] = []
  return {
    sent,
    stored: () => stored,
    reset() {
      stored = initial
      failing = 0
      sent.length = 0
    },
    /** The next saves are refused. */
    fail(times = 1) {
      failing = times
    },
    handlers: [
      http.get(api(path), () => HttpResponse.json(stored)),
      http.put(api(path), async ({ request }) => {
        const body = (await request.json()) as T
        sent.push(body)
        if (failing > 0) {
          failing--
          return failWith(500, 'The disk is full')
        }
        stored = store(body, stored)
        return HttpResponse.json(stored)
      }),
    ],
  }
}

export type RecordServer<T extends object> = ReturnType<typeof recordServer<T>>

interface Play {
  canvas: ReturnType<typeof within>
  userEvent: { click: (element: Element) => Promise<void> }
}

/**
 * Makes one change and reads the request: the whole record as the server had it, with only `change`
 * in it. Then Undo, which sends the record as it was.
 */
export async function expectSavedAtOnce<T extends object>(
  { canvas, userEvent }: Play,
  record: RecordServer<T>,
  act: () => Promise<unknown>,
  change: Partial<T>,
) {
  const before = record.stored()
  const count = record.sent.length
  await act()
  await waitFor(() => expect(record.sent).toHaveLength(count + 1))
  await expect(record.sent[count]).toEqual({ ...before, ...change })
  await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
  await waitFor(() => expect(record.sent).toHaveLength(count + 2))
  await expect(record.sent[count + 1]).toEqual(before)
}
