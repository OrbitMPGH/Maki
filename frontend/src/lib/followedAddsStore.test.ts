import { beforeEach, expect, it } from 'vitest'
import { FollowedAdds, sourceCount, stepProgress, wayProgress, type FollowRow, type NewFollow } from './followedAddsStore'

const series = (id: number, patch: Partial<NewFollow> = {}): NewFollow => ({
  seriesId: id,
  providerId: `p${id}`,
  title: `Series ${id}`,
  cover: null,
  mode: 'All',
  ...patch,
})
const row = (id: number, status: string, patch: Partial<FollowRow> = {}): FollowRow => ({
  id,
  chapterId: 100 + id,
  number: String(id),
  title: null,
  release: false,
  status,
  pagesDone: 0,
  pagesTotal: 0,
  ...patch,
})
const chapter = (number: number) => ({ id: 100 + number, number: String(number), title: null })

let store: FollowedAdds
beforeEach(() => {
  store = new FollowedAdds()
})
const follow = (id: number, patch?: Partial<NewFollow>, quiet?: boolean) => store.follow(store.begin(`p${id}`), series(id, patch), quiet)
const step = (id: number) => store.get(id)?.step
const inToast = () => store.shown().map((add) => add.seriesId)

it('goes from the add to a chapter that can be read', () => {
  follow(1)
  expect(step(1)).toBe('added')
  for (const name of ['a', 'b', 'c']) store.source(1, name, 'Searching')
  expect(step(1)).toBe('matching')
  store.source(1, 'a', 'Matched')
  store.source(1, 'b', 'NoMatch')
  expect(sourceCount(store.get(1)!)).toEqual({ found: 1, asked: 3 })
  expect(stepProgress(store.get(1)!)).toBeCloseTo(2 / 3)
  store.matchFinished(1, 2)
  expect(sourceCount(store.get(1)!)).toEqual({ found: 2, asked: 3 })
  store.row(1, row(1, 'Downloading', { pagesDone: 5, pagesTotal: 20 }))
  expect(step(1)).toBe('downloading')
  expect(stepProgress(store.get(1)!)).toBe(0.25)
  store.row(1, row(1, 'Completed'))
  expect(step(1)).toBe('downloading')
  store.landed(1, chapter(1))
  expect(store.get(1)).toMatchObject({ step: 'ready', chapter: { id: 101, number: '1' } })
})

it('never goes back a step', () => {
  follow(1)
  store.source(1, 'a', 'Matched')
  // Late, and out of order.
  store.source(1, 'a', 'Searching')
  expect(store.get(1)!.sources).toEqual({ a: 'Matched' })
  store.row(1, row(1, 'Downloading'))
  // The first download can start while the match still measures its sources.
  store.source(1, 'b', 'Searching')
  store.matchFinished(1, 1)
  expect(step(1)).toBe('downloading')
  store.source(1, 'c', 'Searching')
  expect(store.get(1)!.sources).not.toHaveProperty('c')
  store.row(1, row(1, 'RateLimited'))
  store.queue(1, [row(1, 'RateLimited')])
  expect(step(1)).toBe('downloading')
  store.landed(1, chapter(1))
  store.row(1, row(2, 'Downloading'))
  store.matchFinished(1, 0)
  expect(step(1)).toBe('ready')
})

it('takes what came in before the add was answered, and only for that series', () => {
  store.source(1, 'a', 'Searching')
  const ticket = store.begin('p1')
  store.source(1, 'a', 'Matched')
  store.source(2, 'a', 'Matched')
  store.matchFinished(1, 0)
  store.follow(ticket, series(1))
  expect(step(1)).toBe('noSource')
  follow(2)
  expect(step(2)).toBe('added')
})

it('ends where nothing more comes by itself', () => {
  follow(1)
  store.matchFinished(1, 0)
  expect(step(1)).toBe('noSource')
  // Somebody chose one.
  store.matchFinished(1, 1)
  expect(step(1)).toBe('matching')

  follow(2, { mode: 'None' })
  store.matchFinished(2, 3)
  expect(step(2)).toBe('idle')
  store.row(2, row(4, 'Downloading'))
  expect(step(2)).toBe('downloading')
})

it('waits in the queue, for Smart too, and fails only when every download did', () => {
  follow(1)
  store.matchFinished(1, 2)
  store.queue(1, [row(1, 'Queued')])
  expect(step(1)).toBe('waiting')
  store.row(1, row(1, 'Failed'))
  store.queue(1, [row(1, 'Failed'), row(2, 'Queued')])
  expect(step(1)).toBe('waiting')
  store.queue(1, [row(1, 'Failed'), row(2, 'Failed')])
  expect(step(1)).toBe('failed')
  store.row(1, row(1, 'FetchingPages'))
  expect(step(1)).toBe('downloading')

  follow(2, { mode: 'Smart' })
  store.queue(2, [])
  expect(step(2)).toBe('added')
  store.matchFinished(2, 2)
  store.queue(2, [])
  expect(step(2)).toBe('waiting')
})

it('is done with an empty queue when only new chapters download, until somebody presses Download', () => {
  for (const [id, mode] of [[1, 'All'], [2, 'MainOnly']] as const) {
    follow(id, { mode })
    store.queue(id, [])
    expect(step(id)).toBe('added')
    store.matchFinished(id, 2)
    store.queue(id, [])
    expect(step(id)).toBe('idle')
    expect(store.marks().size).toBe(0)
    store.row(id, row(id, 'Downloading'))
    expect(step(id)).toBe('downloading')
    store.landed(id, chapter(1))
    store.opened(chapter(1).id!)
  }
})

it('waits for the chapter before the one that arrived first, and names the lowest', () => {
  follow(1)
  store.row(1, row(2, 'Downloading'))
  store.row(1, row(1, 'Downloading'))
  expect(store.get(1)!.current?.id).toBe(1)
  store.row(1, row(2, 'Completed'))
  store.landed(1, chapter(2))
  expect(step(1)).toBe('downloading')
  store.row(1, row(1, 'Failed'))
  expect(store.get(1)).toMatchObject({ step: 'ready', chapter: { number: '2' } })

  follow(2)
  store.row(2, row(11, 'Downloading'))
  store.row(2, row(10, 'Downloading'))
  store.landed(2, chapter(11))
  store.row(2, row(10, 'Completed'))
  expect(store.get(2)).toMatchObject({ step: 'ready', chapter: { id: 110, number: '10' } })
})

it('takes a member from the match to ready without queue events', () => {
  follow(1)
  store.source(1, 'a', 'Matched')
  store.matchFinished(1, 1)
  store.landed(1, { id: 9, number: null, title: null })
  expect(store.get(1)).toMatchObject({ step: 'ready', current: null, chapter: { id: 9 } })
})

it('keeps two series apart, in one toast', () => {
  follow(1)
  follow(2)
  store.source(2, 'a', 'Matched')
  store.landed(1, chapter(1))
  expect([step(1), step(2)]).toEqual(['ready', 'matching'])
  expect(inToast()).toEqual([1, 2])
  expect(wayProgress(store.get(1)!)).toBe(1)
  expect(wayProgress(store.get(2)!)).toBeCloseTo(0.3)
})

it('comes back once after its toast went, when a chapter is ready', () => {
  follow(1)
  store.leave()
  store.matchFinished(1, 2)
  store.row(1, row(1, 'Downloading'))
  expect(inToast()).toEqual([])
  store.landed(1, chapter(1))
  expect(inToast()).toEqual([1])
  store.leave()
  expect(store.get(1)!.over).toBe(true)
  store.landed(1, chapter(2))
  store.row(1, row(3, 'Downloading'))
  expect(inToast()).toEqual([])

  follow(2, {}, true)
  expect(inToast()).toEqual([])
  store.landed(2, chapter(1))
  expect(inToast()).toEqual([2])
})

it('says nothing about a chapter that was opened', () => {
  follow(1)
  store.landed(1, chapter(1))
  expect(store.marks().get('p1')).toBe('ready')
  store.opened(999)
  expect(inToast()).toEqual([1])
  store.opened(101)
  expect(inToast()).toEqual([])
  expect(store.marks().has('p1')).toBe(false)
})

it('marks a card from the press on', () => {
  const ticket = store.begin('p1')
  expect(store.marks().get('p1')).toBe('adding')
  store.follow(ticket, series(1))
  expect(store.marks().get('p1')).toBe('onItsWay')
  store.matchFinished(1, 0)
  expect(store.marks().has('p1')).toBe(false)
  store.drop(store.begin('p5'))
  expect(store.marks().has('p5')).toBe(false)
})

it('forgets a removed series and drops what still comes for it', () => {
  follow(1)
  store.undoing(1)
  store.forget(1)
  expect(store.wasRemoved(1)).toBe(true)
  expect(inToast()).toEqual([])
  const ticket = store.begin('p2')
  store.source(1, 'a', 'Matched')
  store.landed(1, chapter(1))
  expect(store.get(1)).toBeUndefined()
  store.follow(ticket, series(2))
  expect(inToast()).toEqual([2])
})

it('keeps why an Undo failed until the next step, and brings its toast back', () => {
  follow(1)
  store.undoing(1)
  store.leave()
  store.undoFailed(1, 'Busy')
  expect(inToast()).toEqual([1])
  expect(store.get(1)!.undo).toEqual({ reason: 'Busy' })
  store.source(1, 'a', 'Searching')
  expect(store.get(1)!.undo).toBeNull()

  // A chapter came first: it can be read, and nothing is left to undo.
  store.undoing(1)
  store.landed(1, chapter(1))
  store.undoFailed(1, 'A chapter is already on disk.')
  expect(store.get(1)).toMatchObject({ step: 'ready', undo: null })
})

it('hands out the same list until something in the toast changes', () => {
  follow(1)
  store.leave()
  follow(2)
  const before = store.shown()
  store.source(1, 'a', 'Matched')
  expect(store.shown()).toBe(before)
  store.source(2, 'a', 'Matched')
  expect(store.shown()).not.toBe(before)
})
