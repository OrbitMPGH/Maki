let leaving: Promise<unknown> = Promise.resolve()

/** The reader closed, and `written` settles once its last position is on the server (or failed). */
export function noteReaderExit(written: Promise<unknown>): void {
  leaving = written.catch(() => undefined)
}

/** Settles once the reader that closed last has written its position. */
export const readerExit = (): Promise<unknown> => leaving
