import { describe, expect, it } from 'vitest'
import type { ChapterDto } from '../../api/types'
import { chaptersUpTo } from './readUpTo'

const chapter = (id: number, number: number | null, volume: number | null = null, language = 'en') =>
  ({ id, number, volume, language, fileVolume: null }) as ChapterDto
const upTo = (chapters: ChapterDto[], id: number) => chaptersUpTo(chapters, id).map((c) => c.id)

describe('the chapters up to one', () => {
  it('leaves later volumes out when every volume starts again at chapter 1', () => {
    // The order the server lists them in.
    const chapters = [1, 2, 3, 4, 5].flatMap((n) => [chapter(10 + n, n, 1), chapter(20 + n, n, 2)])
    expect(upTo(chapters, 13)).toEqual([11, 12, 13])
    expect(upTo(chapters, 22).sort()).toEqual([11, 12, 13, 14, 15, 21, 22])
  })

  it('goes by number alone when none comes back', () => {
    // A chapter filed under the wrong volume is still an earlier chapter.
    const chapters = [chapter(1, 1, 1), chapter(2, 2, 9), chapter(3, 3, 2), chapter(4, 4), chapter(5, null, 3)]
    expect(upTo(chapters, 3)).toEqual([1, 2, 3])
    expect(upTo(chapters, 4)).toEqual([1, 2, 3, 4])
    expect(upTo(chapters, 5)).toEqual([])
  })

  it('does not take two languages that disagree about the volume for numbers that start over', () => {
    const chapters = [chapter(1, 1, 1), chapter(2, 1, 2, 'es'), chapter(3, 2, 1), chapter(4, 2, 2, 'es')]
    expect(upTo(chapters, 3)).toEqual([1, 2, 3, 4])
  })

  it('places a chapter without a volume by its number, also where the numbers repeat', () => {
    const chapters = [chapter(1, 1, 1), chapter(2, 1, 2), chapter(3, 2, 1), chapter(4, 1.5), chapter(5, 30)]
    expect(upTo(chapters, 3)).toEqual([1, 3, 4])
    expect(upTo(chapters, 5)).toEqual([1, 2, 3, 4, 5])
  })
})
