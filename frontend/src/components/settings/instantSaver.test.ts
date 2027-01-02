import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { InstantSaver, SAVING_AFTER_MS, shownValue, type InstantSaverOptions } from './instantSaver'

const LINGER = 2000

/** A server that answers when told to, and a control that reads its value back like a query cache. */
function setup<T>(value: T, options: Partial<InstantSaverOptions<T>> = {}) {
  const calls: { value: T; ok: () => Promise<void>; fail: (message?: string) => Promise<void> }[] = []
  const settled: boolean[] = []
  const save = vi.fn(
    (next: T) =>
      new Promise<void>((resolve, reject) => {
        calls.push({
          value: next,
          ok: async () => {
            saver.options = { ...saver.options, value: next }
            resolve()
            await vi.advanceTimersByTimeAsync(0)
          },
          fail: async (message = 'no') => {
            reject(new Error(message))
            await vi.advanceTimersByTimeAsync(0)
          },
        })
      }),
  )
  const saver: InstantSaver<T> = new InstantSaver<T>({
    value,
    save,
    settleMs: 0,
    linger: () => LINGER,
    onSettled: (ok) => settled.push(ok),
    ...options,
  })
  return { saver, calls, save, settled, shown: () => shownValue(saver.state, saver.options.value), sent: () => calls.map((c) => c.value) }
}

beforeEach(() => {
  vi.useFakeTimers()
})
afterEach(() => {
  vi.useRealTimers()
})

describe('InstantSaver', () => {
  it('shows the change at once, says Saved, and leaves after the linger', async () => {
    const { saver, calls, settled, shown } = setup('a')
    saver.change('b')
    expect(shown()).toBe('b')
    expect(saver.state.phase).toBe('idle')
    await calls[0].ok()
    expect(saver.state).toMatchObject({ phase: 'saved', canUndo: true })
    expect(settled).toEqual([true])
    await vi.advanceTimersByTimeAsync(LINGER - 1)
    expect(saver.state.phase).toBe('saved')
    await vi.advanceTimersByTimeAsync(1)
    expect(saver.state).toMatchObject({ phase: 'idle', canUndo: false })
    expect(shown()).toBe('b')
  })

  it('says it is saving only when that takes a moment', async () => {
    const { saver, calls } = setup('a')
    saver.change('b')
    await vi.advanceTimersByTimeAsync(SAVING_AFTER_MS - 1)
    expect(saver.state.phase).toBe('idle')
    await vi.advanceTimersByTimeAsync(1)
    expect(saver.state.phase).toBe('saving')
    await calls[0].ok()
    expect(saver.state.phase).toBe('saved')
  })

  it('stays while the pointer or focus is on it', async () => {
    const { saver, calls } = setup('a')
    saver.change('b')
    await calls[0].ok()
    saver.hold()
    await vi.advanceTimersByTimeAsync(LINGER * 5)
    expect(saver.state.phase).toBe('saved')
    saver.release()
    await vi.advanceTimersByTimeAsync(LINGER)
    expect(saver.state.phase).toBe('idle')
  })

  it('stays until the next change when notifications are kept until dismissed', async () => {
    const { saver, calls } = setup('a', { linger: () => Infinity })
    saver.change('b')
    await calls[0].ok()
    await vi.advanceTimersByTimeAsync(600_000)
    expect(saver.state.phase).toBe('saved')
  })

  it('undoes by saving the old value, and offers no second Undo', async () => {
    const { saver, calls, shown, sent } = setup('a')
    saver.change('b')
    await calls[0].ok()
    saver.hold()
    saver.undo()
    expect(shown()).toBe('a')
    await calls[1].ok()
    expect(sent()).toEqual(['b', 'a'])
    expect(saver.state).toMatchObject({ phase: 'saved', canUndo: false })
    // The button that was held is gone, and so is its hold.
    await vi.advanceTimersByTimeAsync(LINGER)
    expect(saver.state.phase).toBe('idle')
  })

  // The daily scan has a switch on two cards, and the server moves the start page when Home is turned off.
  it('follows the stored value when something else puts the first value back', async () => {
    const { saver, calls, save, shown, sent } = setup(false)
    const stored = (value: boolean) => {
      saver.options = { ...saver.options, value }
    }
    saver.change(true)
    await calls[0].ok()
    expect(shown()).toBe(true)
    stored(false)
    expect(shown()).toBe(false)
    // Nothing is left to undo, so Undo only puts itself away.
    saver.undo()
    expect(save).toHaveBeenCalledTimes(1)
    expect(saver.state).toMatchObject({ phase: 'idle', canUndo: false })
    // The choice shown before can be made again.
    saver.change(true)
    expect(sent()).toEqual([true, true])
  })

  it('keeps the choice until the stored value has caught up with the save', async () => {
    const answers: (() => void)[] = []
    const { saver, shown } = setup('a', { save: () => new Promise<void>((resolve) => answers.push(resolve)) })
    saver.change('b')
    answers[0]()
    await vi.advanceTimersByTimeAsync(0)
    saver.options = { ...saver.options }
    expect(shown()).toBe('b')
    saver.options = { ...saver.options, value: 'b' }
    saver.undo()
    expect(shown()).toBe('a')
  })

  it('puts the old value back when the save fails, stays, and tries again', async () => {
    const { saver, calls, settled, shown, sent } = setup('a')
    saver.change('b')
    await calls[0].fail('full')
    expect(shown()).toBe('a')
    expect(saver.state).toMatchObject({ phase: 'failed', error: new Error('full'), canUndo: false })
    await vi.advanceTimersByTimeAsync(LINGER * 5)
    expect(saver.state.phase).toBe('failed')
    saver.retry()
    expect(shown()).toBe('b')
    await calls[1].ok()
    expect(sent()).toEqual(['b', 'b'])
    expect(saver.state).toMatchObject({ phase: 'saved', canUndo: true })
    expect(settled).toEqual([false, true])
  })

  it('ends on the last value when changes come faster than answers', async () => {
    const { saver, calls, settled, shown, sent } = setup('a')
    saver.change('b')
    saver.change('c')
    saver.change('d')
    // Never two at once, so an answer that comes late has nothing to overtake.
    expect(sent()).toEqual(['b'])
    await calls[0].ok()
    expect(shown()).toBe('d')
    expect(sent()).toEqual(['b', 'd'])
    await calls[1].ok()
    expect(shown()).toBe('d')
    expect(settled).toEqual([true])
    saver.undo()
    expect(shown()).toBe('a')
  })

  it('sends the last value even when the one before it failed', async () => {
    const { saver, calls, shown } = setup('a')
    saver.change('b')
    saver.change('c')
    await calls[0].fail()
    expect(saver.state.phase).not.toBe('failed')
    await calls[1].ok()
    expect(shown()).toBe('c')
    expect(saver.state.phase).toBe('saved')
  })

  it('goes back to the last value that was stored, not the one before it', async () => {
    const { saver, calls, shown } = setup('a')
    saver.change('b')
    saver.change('c')
    await calls[0].ok()
    await calls[1].fail()
    expect(shown()).toBe('b')
  })

  it('stores the old value again when a switch is flipped back during its save', async () => {
    const { saver, calls, shown, sent } = setup(false)
    saver.change(true)
    saver.change(false)
    await calls[0].ok()
    expect(sent()).toEqual([true, false])
    await calls[1].ok()
    expect(shown()).toBe(false)
    expect(saver.state).toMatchObject({ phase: 'saved', canUndo: false })
  })

  it('saves a stepper once, a moment after the last press, and undoes all of it', async () => {
    const { saver, calls, shown, sent } = setup(2, { settleMs: 600 })
    for (const n of [3, 4, 5]) {
      saver.change(n)
      await vi.advanceTimersByTimeAsync(500)
    }
    expect(shown()).toBe(5)
    expect(sent()).toEqual([])
    await vi.advanceTimersByTimeAsync(100)
    expect(sent()).toEqual([5])
    await calls[0].ok()
    // Undo is one press, so it does not wait.
    saver.undo()
    expect(sent()).toEqual([5, 2])
  })

  it('says nothing about a stepper pressed up and down again', async () => {
    const { saver, save, settled } = setup(2, { settleMs: 600 })
    saver.change(3)
    saver.change(2)
    await vi.advanceTimersByTimeAsync(600)
    expect(save).not.toHaveBeenCalled()
    expect(saver.state.phase).toBe('idle')
    expect(settled).toEqual([])
  })

  it('keeps waiting for a stepper that is pressed again while a save is on its way', async () => {
    const { saver, calls, sent, settled } = setup(2, { settleMs: 600 })
    saver.change(3)
    await vi.advanceTimersByTimeAsync(600)
    saver.change(4)
    await calls[0].ok()
    expect(settled).toEqual([])
    await vi.advanceTimersByTimeAsync(600)
    expect(sent()).toEqual([3, 4])
    await calls[1].ok()
    expect(settled).toEqual([true])
  })

  it('sends a waiting change when its card goes away', () => {
    const { saver, sent } = setup(2, { settleMs: 600 })
    saver.change(3)
    saver.flush()
    expect(sent()).toEqual([3])
  })

  it('works for a value stored on this device, and one that cannot be', () => {
    let stored = 'a'
    const { saver, shown } = setup('a', { save: (next) => void (stored = next) })
    saver.change('b')
    expect(stored).toBe('b')
    expect(shown()).toBe('b')
    expect(saver.state.phase).toBe('saved')
    saver.options = { ...saver.options, value: 'b', save: () => { throw new Error('blocked') } }
    saver.change('c')
    expect(shown()).toBe('b')
    expect(saver.state.phase).toBe('failed')
  })

  it('compares an order by its items', async () => {
    const { saver, save, calls, shown } = setup(['a', 'b'])
    saver.change(['a', 'b'])
    expect(save).not.toHaveBeenCalled()
    saver.change(['b', 'a'])
    await calls[0].ok()
    expect(shown()).toEqual(['b', 'a'])
  })

  it('follows the stored value once it moves for another reason', async () => {
    const { saver, calls, shown } = setup('a')
    saver.change('b')
    await calls[0].ok()
    saver.options = { ...saver.options, value: 'z' }
    expect(shown()).toBe('z')
  })

  it('keeps the new value on screen until a slower refetch brings it', async () => {
    const { saver, save, shown } = setup('a', { save: async () => {} })
    saver.change('b')
    await vi.advanceTimersByTimeAsync(0)
    expect(save).not.toHaveBeenCalled()
    expect(saver.options.value).toBe('a')
    expect(shown()).toBe('b')
  })
})
