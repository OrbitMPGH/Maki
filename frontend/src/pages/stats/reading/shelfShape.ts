/** How wide a cover stands on a phone's three columns: two of them, one and a half, or one. */
export type PhoneCell = 'big' | 'half' | 'third'

export interface ShelfShape {
  /** Columns on a wide screen. */
  columns: number
  cells: { big: boolean; phone: PhoneCell }[]
}

/**
 * Where `count` covers stand so that no cell is left empty. On a wide screen there are two rows, and a big
 * cover takes two columns of both: one of them with an odd count, the first two with an even one. A phone
 * has three columns, and its first covers make up for a count that doesn't divide by three.
 */
export function shelfShape(count: number): ShelfShape {
  const bigs = count === 0 ? 0 : count % 2 === 1 ? 1 : 2
  const halves = count === 1 || count % 3 === 0 ? 0 : count % 3 === 2 ? 2 : 4
  return {
    columns: bigs * 2 + (count - bigs) / 2,
    cells: Array.from({ length: count }, (_, i) => ({
      big: i < bigs,
      phone: i < halves ? 'half' : i === 0 ? 'big' : 'third',
    })),
  }
}
