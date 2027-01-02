/** How much of a bar is filled, 0 to 100. Always value over total: never scaled, never a minimum. */
export function progressLength(value: number, max = 100): number {
  if (!(max > 0) || !(value > 0)) return 0
  return Math.min(100, (value / max) * 100)
}
