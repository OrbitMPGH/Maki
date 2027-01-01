import { describe, expect, it } from 'vitest'
import { clampToChapter, currentStripPage, endOfPart, flattenStrip, sameStrip } from './stripParts'

const a = { chapterId: 1, first: 2, urls: ['a2', 'a3', 'a4'] }
const b = { chapterId: 2, first: 0, urls: ['b0', 'b1'] }

describe('flattenStrip', () => {
  it('knows each page by its chapter and its number', () => {
    const flat = flattenStrip([a, b])
    expect(flat.srcs).toEqual(['a2', 'a3', 'a4', 'b0', 'b1'])
    expect(flat.owners[flat.index.get('a3')!]).toEqual({ chapterId: 1, page: 3 })
    expect(flat.owners[flat.index.get('b1')!]).toEqual({ chapterId: 2, page: 1 })
    expect(flat.parts).toEqual([{ chapterId: 1, start: 0, count: 3 }, { chapterId: 2, start: 3, count: 2 }])
  })

  it('is the same strip until its pages change', () => {
    expect(sameStrip(flattenStrip([a, b]), flattenStrip([{ ...a, urls: [...a.urls] }, b]))).toBe(true)
    expect(sameStrip(flattenStrip([a, b]), flattenStrip([b]))).toBe(false)
    expect(sameStrip(flattenStrip([a]), flattenStrip([{ ...a, first: 0 }]))).toBe(false)
  })
})

describe('currentStripPage', () => {
  const { parts } = flattenStrip([a, b])
  const none = () => false

  it('takes the page in the middle, whichever chapter it is of', () => {
    expect(currentStripPage(parts, 1, 1, none, false)).toEqual({ index: 1, end: false })
    expect(currentStripPage(parts, 3, 1, none, false)).toEqual({ index: 3, end: false })
    expect(currentStripPage(parts, 2, 2, none, false)).toEqual({ index: 2, end: false })
  })

  it('takes the last page once the end of the chapter in the middle is in view', () => {
    expect(currentStripPage(parts, 1, 1, (part) => part === 0, false)).toEqual({ index: 2, end: true })
    // The end of the chapter above says nothing once the middle has passed it.
    expect(currentStripPage(parts, 3, 1, (part) => part === 0, false)).toEqual({ index: 3, end: false })
  })

  it('stays in the present chapter while a divider fills the middle', () => {
    expect(currentStripPage(parts, null, 1, none, false)).toBeNull()
    expect(currentStripPage(parts, null, 1, (part) => part === 0, false)).toEqual({ index: 2, end: true })
    expect(currentStripPage(parts, null, 2, (part) => part === 0, false)).toBeNull()
  })

  it('reaches a last chapter too short for the middle only at the very bottom', () => {
    expect(currentStripPage(parts, 2, 1, () => true, false)).toEqual({ index: 2, end: true })
    expect(currentStripPage(parts, 2, 1, () => true, true)).toEqual({ index: 4, end: true })
  })
})

describe('clampToChapter', () => {
  it('keeps a jump from its start to its end at the bottom of the screen', () => {
    expect(clampToChapter(50, 1000, 5000, 800)).toBe(1000)
    expect(clampToChapter(2000, 1000, 5000, 800)).toBe(2000)
    expect(clampToChapter(9000, 1000, 5000, 800)).toBe(4200)
  })

  it('centres a chapter shorter than the screen', () => {
    expect(clampToChapter(0, 1000, 1200, 800)).toBe(700)
  })
})

describe('endOfPart', () => {
  const part = { chapterId: 1, start: 3, count: 4 }
  const end = (drawn: number[], failed: number[], offline = false) =>
    endOfPart(part, (index) => drawn.includes(index), (index) => failed.includes(index), offline)
  it('takes the last page', () => expect(end([6], [])).toBe('shown'))
  it('takes the page before it when only the last cannot be loaded', () => expect(end([5], [6])).toBe('shown'))
  it('waits for a last page still on its way', () => expect(end([5], [])).toBe('loading'))
  it('waits for the connection to say that', () => expect(end([5], [6], true)).toBe('lost'))
  it('is not reached over pages that never showed', () => expect(end([3, 4], [5, 6])).toBe('lost'))
  it('leaves the chapter above out of it', () =>
    expect(endOfPart({ chapterId: 1, start: 3, count: 1 }, (index) => index === 2, (index) => index === 3, false)).toBe('lost'))
})
