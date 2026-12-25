/**
 * The marks of a chart's value axis, from 0 to the first one at or above `max`. Steps are 1, 2 or 5
 * times a power of ten, at most five of them, so the axis ends close to the tallest bar: 33 gives
 * 40, 279 gives 300. `whole` is for counts, which have no half steps and at least four marks.
 */
export function axisTicks(max: number, whole: boolean): number[] {
  if (max <= 0 || (whole && max <= 4)) return [0, 1, 2, 3, 4]
  const least = max / 5
  const base = 10 ** Math.floor(Math.log10(least))
  const nice = [1, 2, 5, 10].map((n) => n * base).find((n) => n >= least * (1 - 1e-9)) ?? base * 10
  const step = whole ? Math.max(1, nice) : nice
  const count = Math.ceil(max / step - 1e-9)
  // Adding tenths up leaves 0.30000000000000004.
  return Array.from({ length: count + 1 }, (_, i) => Number((i * step).toPrecision(12)))
}

/** Below this width in px, two date labels meet. */
const NARROW = 480

/** Every how many bars a date label is written: about eight on a wide chart, half that on a phone. */
export function labelEvery(bars: number, width: number): number {
  const step = Math.max(1, Math.ceil(bars / 8))
  return width < NARROW ? step * 2 : step
}
