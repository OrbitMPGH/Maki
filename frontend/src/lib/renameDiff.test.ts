import { describe, expect, it } from 'vitest'
import { renameDiff } from './renameDiff'

const changes = (from: string, to: string) => renameDiff(from, to).map((part) => part.change)
const text = (from: string, to: string) => renameDiff(from, to).map((p) => p.head + p.change + p.tail).join('')

describe('renameDiff', () => {
  it('marks the folder and the file apart', () => {
    expect(changes('Frieren/Frieren - 001.cbz', 'Frieren (2020)/Frieren - Ch.001.cbz')).toEqual([' (2020)', 'Ch.001'])
  })

  it('marks nothing in a folder that stays', () => {
    expect(changes('Frieren/Vol. 1/001.cbz', 'Frieren/Vol. 1/Ch. 001.cbz')).toEqual(['', '', 'Ch. '])
  })

  it('compares the whole path when a folder is added', () => {
    expect(changes('Frieren/001.cbz', 'Frieren/Vol. 1/001.cbz')).toEqual(['Vol. 1/'])
  })

  it('marks the word a character was taken out of', () => {
    expect(changes('Frieren: End/1.cbz', 'Frieren End/1.cbz')).toEqual(['Frieren', ''])
    expect(changes('x- End', 'x End')).toEqual(['x'])
    expect(changes('[Group] Berserk 1', 'Berserk 1')).toEqual(['Berserk'])
  })

  it('marks whole words, not the letters two words share', () => {
    expect(changes('Chapter 0028.cbz', 'Ch.28.cbz')).toEqual(['Ch.28'])
    expect(changes('Chapter 0010.5.cbz', 'Vol.1 Ch.10.5.cbz')).toEqual(['Vol.1 Ch.10.5'])
  })

  it.each([
    ['A: b/c.cbz', 'A b/c.cbz'],
    ['A/b.cbz', 'C/d.cbz'],
    ['A/b.cbz', 'A/x/b.cbz'],
    ['b.cbz', 'c.cbz'],
  ])('keeps every character of the new path, %s to %s', (from, to) => {
    expect(text(from, to)).toBe(to)
  })
})
