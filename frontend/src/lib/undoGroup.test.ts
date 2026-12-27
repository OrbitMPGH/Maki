import { expect, it, vi } from 'vitest'
import { coversOf, namesOf, UndoGroup, type UndoEntry } from './undoGroup'

const entry = (name: string, patch: Partial<UndoEntry> = {}): UndoEntry => ({
  name,
  covers: [`/${name}.jpg`],
  undo: () => undefined,
  ...patch,
})

it('undoes newest first and waits for each', async () => {
  const log: string[] = []
  const slow = (name: string, ms: number) =>
    entry(name, {
      undo: async () => {
        log.push(`${name} starts`)
        await new Promise((resolve) => setTimeout(resolve, ms))
        log.push(`${name} done`)
      },
    })
  const group = new UndoGroup([slow('a', 1)], () => undefined)
  expect(group.join(slow('b', 20))).toBe(true)
  await group.undo()
  expect(log).toEqual(['b starts', 'b done', 'a starts', 'a done'])
  expect(group.phase).toBe('settled')
})

it('keeps only what failed for another try', async () => {
  let reachable = false
  const undone = vi.fn()
  const phases: string[] = []
  const group: UndoGroup = new UndoGroup(
    [
      entry('a', { undo: () => undone('a') }),
      entry('b', {
        undo: () => {
          if (!reachable) throw new Error('No connection')
          undone('b')
        },
      }),
      entry('c', { undo: () => undone('c') }),
    ],
    () => phases.push(group.phase),
  )
  await group.undo()
  expect(group.phase).toBe('failed')
  expect(group.restored).toBe(2)
  expect(group.reason).toBe('No connection')
  expect(group.entries.map((e) => e.name)).toEqual(['b'])

  reachable = true
  await group.undo()
  expect(undone.mock.calls.flat()).toEqual(['c', 'a', 'b'])
  expect(phases).toEqual(['undoing', 'failed', 'undoing', 'settled'])
})

it('gives each entry one answer, undo or keep', async () => {
  const keep = vi.fn()
  const undo = vi.fn()
  const kept = new UndoGroup([entry('a', { keep, undo })], () => undefined)
  kept.keep('timeout')
  kept.keep('closed')
  await kept.undo()
  expect(keep).toHaveBeenCalledExactlyOnceWith('timeout')
  expect(undo).not.toHaveBeenCalled()

  keep.mockClear()
  const undone = new UndoGroup([entry('a', { keep, undo })], () => undefined)
  const running = undone.undo()
  undone.keep('closed')
  await running
  await undone.undo()
  expect(undo).toHaveBeenCalledOnce()
  expect(keep).not.toHaveBeenCalled()
})

it('keeps what a failed undo left once the toast goes', async () => {
  const keep = vi.fn()
  const back = vi.fn()
  const fails = () => {
    throw new Error('No connection')
  }
  const group = new UndoGroup([entry('a', { keep: back }), entry('b', { keep, undo: fails })], () => undefined)
  await group.undo()
  expect(group.phase).toBe('failed')
  group.keep('closed')
  group.keep('closed')
  expect(keep).toHaveBeenCalledExactlyOnceWith('closed')
  expect(back).not.toHaveBeenCalled()
  expect(group.phase).toBe('settled')
})

it('takes no more once Undo was pressed', async () => {
  const group = new UndoGroup([entry('a')], () => undefined)
  const running = group.undo()
  expect(group.join(entry('b'))).toBe(false)
  await running
  expect(group.join(entry('b'))).toBe(false)
})

it('names the first, counts the rest and shows three covers, each once', () => {
  const entries = [entry('a'), entry('b'), entry('a'), entry('c'), entry('d')]
  expect(namesOf(entries)).toEqual({ first: 'a', more: 4 })
  expect(coversOf(entries)).toEqual(['/b.jpg', '/c.jpg', '/d.jpg'])
  expect(coversOf([entry('a', { covers: [null, undefined] })])).toEqual([])
})
