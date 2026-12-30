/** Covers in a row stand at least this far apart, in px. */
const GAP = 8

/** How far a cover may stand from its own point before it joins the one beside it, in cover widths. */
const MAX_SHIFT = 0.75

const ROWS = 2

export interface PlacedCover<T> {
  /** One series, or more that stand on the same spot, the least read first. */
  items: T[]
  /** Its start edge, in px from the start of the line. */
  x: number
  /** 0 stands on the line, 1 above it. */
  row: number
}

/** Where a point of a series (0 to 1) falls on the line, as the start edge of a cover centred on it. */
export const pointAt = (measure: number, width: number, cover: number) =>
  Math.min(1, Math.max(0, measure)) * Math.max(0, width - cover)

/**
 * Covers at the point each series was left. Ones too close together take the second row, then move a
 * little on, and what still has no room is stacked on its neighbour.
 */
export function placeCovers<T extends { measure: number }>(items: T[], width: number, cover: number): PlacedCover<T>[] {
  const placed: PlacedCover<T>[] = []
  const last: (PlacedCover<T> | undefined)[] = Array.from({ length: ROWS }, () => undefined)
  for (const item of [...items].sort((a, b) => a.measure - b.measure)) {
    const at = pointAt(item.measure, width, cover)
    let row = 0
    let x = Infinity
    for (let r = 0; r < ROWS; r++) {
      const free = last[r] ? Math.max(at, last[r]!.x + cover + GAP) : at
      if (free < x) {
        x = free
        row = r
      }
    }
    if (x - at > cover * MAX_SHIFT || x > width - cover) {
      const beside = last.reduce((near, spot) =>
        spot && (!near || Math.abs(spot.x - at) < Math.abs(near.x - at)) ? spot : near,
      )
      if (beside) {
        beside.items.push(item)
        continue
      }
    }
    const spot = { items: [item], x, row }
    placed.push(spot)
    last[row] = spot
  }
  return placed
}
