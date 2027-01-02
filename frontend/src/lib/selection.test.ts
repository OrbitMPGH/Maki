import { describe, expect, it } from 'vitest'
import type { SeriesMapFile } from '../api/health'
import { addPicks, deleteCalls, mapPick, pickedOf, picksBySeries, planDelete, runDeletes, settledBy, withoutPicks, type HealthPick } from './healthPicks'
import { addShown, allShownPicked, dropGone, hiddenPicks, removeShown } from './selection'

describe('selection', () => {
  it('a filter that hides two of five picks leaves five', () => {
    const selected = new Set([1, 2, 3, 4, 5])
    const everything = new Set([1, 2, 3, 4, 5, 6, 7])
    const shown = new Set([1, 3, 5, 6])
    expect(dropGone(selected, everything)).toBe(selected)
    expect(hiddenPicks(selected, shown)).toEqual([2, 4])
  })

  it('"All" under a filter adds only the shown ones and keeps the hidden picks', () => {
    expect([...addShown(new Set([1, 2]), [2, 3, 4])]).toEqual([1, 2, 3, 4])
  })

  it('"All" pressed again takes only the shown ones away', () => {
    const all = addShown(new Set([1, 2]), [2, 3, 4])
    expect(allShownPicked(all, [2, 3, 4])).toBe(true)
    expect([...removeShown(all, [2, 3, 4])]).toEqual([1])
  })

  it('nothing shown is not all picked', () => {
    expect(allShownPicked(new Set([1]), [])).toBe(false)
  })

  it('a removed series is dropped, with the filter hiding it and with the filter showing it', () => {
    const selected = new Set([1, 2, 3])
    const left = dropGone(selected, new Set([1, 3, 4]))
    expect([...left]).toEqual([1, 3])
    // Hidden or shown makes no difference to what is dropped, only to what is said.
    expect(hiddenPicks(left, new Set([4]))).toEqual([1, 3])
    expect(hiddenPicks(left, new Set([1, 3, 4]))).toEqual([])
  })

  it('an unknown list drops nothing, an empty known list drops everything', () => {
    const selected = new Set([1, 2])
    expect(dropGone(selected, undefined)).toBe(selected)
    expect(dropGone(selected, new Set()).size).toBe(0)
  })

  it('hidden picks come in the order they were picked', () => {
    expect(hiddenPicks(new Set([9, 2, 7, 1]), new Set([7]))).toEqual([9, 2, 1])
  })
})

const pick = (over: Partial<HealthPick> = {}): HealthPick => ({
  version: 'v1',
  relativePath: 'a.cbz',
  spare: false,
  fromDuplicates: false,
  kinds: [],
  reviewed: false,
  ...over,
})
const ids = (refs: { id: number }[]) => refs.map((f) => f.id)

describe('Health picks', () => {
  it('a file picked from a map knows its series, and as a duplicate it keeps its kept copy', () => {
    const file = (id: number, over: Partial<SeriesMapFile>) =>
      ({ id, version: 'v1', relativePath: `${id}.cbz`, kinds: [], spare: false, reviewed: false, ...over }) as SeriesMapFile
    const selected = new Map([
      mapPick(file(1, { kinds: ['duplicate'] }), 7),
      mapPick(file(2, { kinds: ['duplicate', 'unlinked'], spare: true }), 7),
      mapPick(file(3, { kinds: ['missing'] }), 8),
      [4, pick()] as [number, HealthPick],
    ])
    const plan = planDelete(selected)
    expect([ids(plan.files), ids(plan.spares), plan.kept]).toEqual([[3, 4], [2], [1]])
    expect(plan.gone).toBe(1)
    expect([...picksBySeries(selected)]).toEqual([[7, 2], [8, 1]])
  })

  it('a kept copy picked under Duplicates is not deletable until it is picked again by itself', () => {
    const underDuplicates = addPicks(new Map(), [
      [1, pick({ fromDuplicates: true })],
      [2, pick({ fromDuplicates: true, spare: true })],
    ])
    expect(planDelete(underDuplicates)).toMatchObject({ files: [], kept: [1] })
    expect(ids(planDelete(underDuplicates).spares)).toEqual([2])

    // The whole page under another filter, with a newer version of the same file on it.
    const wholePage = addPicks(underDuplicates, [
      [1, pick({ version: 'v2' })],
      [3, pick()],
    ])
    expect(wholePage.get(1)).toMatchObject({ version: 'v1', fromDuplicates: true })
    expect(ids(planDelete(wholePage).files)).toEqual([3])

    const again = new Map(wholePage)
    again.delete(1)
    expect(ids(planDelete(addPicks(again, [[1, pick({ version: 'v2' })]])).files)).toEqual([3, 1])
  })

  it('a mix of spare copies and other files gives two calls, the others before the spares', () => {
    const calls = deleteCalls(
      planDelete(
        new Map([
          [1, pick({ fromDuplicates: true, spare: true })],
          [2, pick()],
        ]),
      ),
    )
    expect(calls.map((c) => [c.spares, ids(c.files)])).toEqual([
      [false, [2]],
      [true, [1]],
    ])
  })

  it('an action takes only what it handled, and leaves what was picked while it ran', () => {
    const picked = new Map([1, 2, 3].map((id): [number, HealthPick] => [id, pick()]))
    const meanwhile = addPicks(picked, [[4, pick()]])
    expect([...withoutPicks(meanwhile, [1, 3]).keys()]).toEqual([2, 4])
  })

  it('a delete is done with its own files and the copies it kept, not with the picks of another series', () => {
    const ofB = new Map<number, HealthPick>([
      [1, pick({ fromDuplicates: true })],
      [2, pick({ fromDuplicates: true, spare: true })],
      [3, pick()],
    ])
    const picked = addPicks(new Map([[9, pick({ seriesId: 1 })]]), ofB)
    expect([...withoutPicks(picked, settledBy(planDelete(ofB), new Set([3]))).keys()]).toEqual([9, 3])
  })

  it('a series is picked by the files the filter lists, not by the number of its picks', () => {
    const map = (...listed: number[]) => ({
      files: [1, 2, 3, 4].map((id) => ({ id, listed: listed.includes(id) }) as SeriesMapFile),
    })
    const selected = new Map([1, 2, 3].map((id): [number, HealthPick] => [id, pick({ seriesId: 7 })]))
    expect([map(1, 2, 3), map(3, 4), map(4)].map((m) => pickedOf(selected, m))).toEqual(['all', 'some', 'none'])
  })

  it('250 files give three calls', () => {
    const many = new Map(Array.from({ length: 250 }, (_, i): [number, HealthPick] => [i, pick()]))
    expect(deleteCalls(planDelete(many)).map((c) => c.files.length)).toEqual([100, 100, 50])
  })

  it('a kept copy goes first, so its spare is refused, stays picked and counts as refused', async () => {
    const picked = new Map([
      [2, pick({ fromDuplicates: true, spare: true, relativePath: 'spare.cbz' })],
      [1, pick({ relativePath: 'kept.cbz' })],
    ])
    const onDisk = new Set([1, 2])
    const sent: boolean[] = []
    const outcome = await runDeletes(deleteCalls(planDelete(picked)), async ({ files, spares }) => {
      sent.push(spares)
      const refused = spares && !onDisk.has(1) ? files : []
      for (const f of files) if (!refused.includes(f)) onDisk.delete(f.id)
      return {
        deleted: files.length - refused.length,
        failures: refused.map((f) => ({ id: f.id, relativePath: f.relativePath, message: 'last copy' })),
      }
    })
    expect(sent).toEqual([false, true])
    expect(onDisk).toEqual(new Set([2]))
    expect(outcome).toMatchObject({ deleted: 1, remaining: new Set([2]) })
    expect(outcome.failures).toHaveLength(1)
  })

  it('a call that fails as a whole stops the rest and keeps them picked', async () => {
    const many = new Map(Array.from({ length: 250 }, (_, i): [number, HealthPick] => [i, pick()]))
    let sent = 0
    const outcome = await runDeletes(deleteCalls(planDelete(many)), async ({ files }) => {
      if (++sent === 2) throw new Error('offline')
      return { deleted: files.length }
    })
    expect(sent).toBe(2)
    expect(outcome.deleted).toBe(100)
    expect(outcome.remaining.size).toBe(150)
    expect(outcome.error).toBeInstanceOf(Error)
  })
})
