import { roundBand, type StripFramingTrace } from './adaptiveDebug'

export type StripBand = { top: number; bottom: number }

const EDGE_PAD = 7
const MIN_GUTTER_SHARE = 0.025
const MAX_JOIN_GUTTER_SHARE = 0.075
const MIN_STEP_SHARE = 0.12
// When a section ends within a tiny border sliver past the screen edge, advancing to the next
// section may cross that sliver instead of forcing an awkward 85% middle step.
const MAX_SLIVER_SHARE = 0.025
const MIN_TALL_TOP_STEP_SHARE = 0.5

export function mergeStripBands(bands: StripBand[]): StripBand[] {
  const merged: StripBand[] = []
  for (const band of bands.sort((a, b) => a.top - b.top)) {
    const last = merged.at(-1)
    if (last && band.top <= last.bottom + 1) last.bottom = Math.max(last.bottom, band.bottom)
    else merged.push({ ...band })
  }
  return merged
}

/** Work in reading order so the leading edge of either turn is handled the same way. */
export function frameStripSection(
  from: number,
  height: number,
  max: number,
  direction: 1 | -1,
  coverage: StripBand[],
  gutters: StripBand[],
  stripStart: number | undefined,
  stripEnd: number | undefined,
  onTrace?: (trace: StripFramingTrace) => void,
): number | undefined {
  const orient = (band: StripBand): StripBand =>
    direction > 0 ? band : { top: -band.bottom, bottom: -band.top }
  const start = direction > 0 ? from : -(from + height)
  const edge = start + height
  const orientedCoverage = coverage.map(orient)
  const range = orientedCoverage.find((band) => band.top <= edge && edge <= band.bottom)
  const emit = onTrace
    ? (fields: Partial<StripFramingTrace> & { outcome: StripFramingTrace['outcome'] }) =>
        onTrace({
          direction,
          from: Math.round(from * 10) / 10,
          height,
          max,
          start: Math.round(start * 10) / 10,
          edge: Math.round(edge * 10) / 10,
          coverage: orientedCoverage.map(roundBand),
          gaps: [],
          firstGap: -1,
          usedNextSection: false,
          joinedEarlier: 0,
          joinedLater: 0,
          ...fields,
        })
    : undefined

  if (!range) {
    emit?.({ outcome: 'no-coverage' })
    return
  }

  const firstEdge = direction > 0 ? stripStart : stripEnd === undefined ? undefined : -stripEnd
  const lastEdge = direction > 0 ? stripEnd : stripStart === undefined ? undefined : -stripStart
  const rangeStart = firstEdge !== undefined && firstEdge >= range.top ? firstEdge : undefined
  const rangeEnd = lastEdge !== undefined && lastEdge <= range.bottom ? lastEdge : undefined
  const gaps = gutters.map(orient)
    .filter((gap) => gap.top >= range.top && gap.bottom <= range.bottom &&
      gap.bottom - gap.top >= Math.max(EDGE_PAD * 2, height * MIN_GUTTER_SHARE))
    .sort((a, b) => a.top - b.top)

  const sectionTop = (index: number) => gaps[index]?.bottom ?? rangeStart
  const sectionBottom = (index: number) => gaps[index]?.top ?? rangeEnd
  const usableHeight = height - EDGE_PAD * 2
  const joinLimit = height * MAX_JOIN_GUTTER_SHARE
  const minStep = height * MIN_STEP_SHARE
  const minTallTopStep = height * MIN_TALL_TOP_STEP_SHARE
  const gapSize = (index: number) => {
    const gap = gaps[index]
    return gap ? gap.bottom - gap.top : Infinity
  }

  let lastAttempt: Partial<StripFramingTrace> & { outcome: StripFramingTrace['outcome'] } = { outcome: 'no-section' }

  const frame = (firstGap: number, edgeSliver = EDGE_PAD): number | undefined => {
    let beforeIndex = firstGap
    let afterIndex = firstGap + 1
    let top = sectionTop(beforeIndex)
    let bottom = sectionBottom(afterIndex)
    let joinedEarlier = 0
    let joinedLater = 0
    if (bottom === undefined) {
      // A tall section past a gutter near or below the edge may end beyond the sampled lookahead.
      // Once the sampled extent past `top` already exceeds the screen, start it at the top edge.
      const before = gaps[beforeIndex]
      if (
        top !== undefined &&
        range.bottom - top > usableHeight &&
        before &&
        before.top <= edge + edgeSliver &&
        before.bottom - EDGE_PAD >= start + minTallTopStep
      ) {
        const next = before.bottom - EDGE_PAD
        lastAttempt = {
          beforeIndex,
          afterIndex,
          sectionTop: top,
          sectionBottom: bottom,
          beforeGap: roundBand(before),
          joinedEarlier,
          joinedLater,
          rawNext: Math.round(next * 10) / 10,
          outcome: 'tall-top-after-gutter',
        }
        return next
      }
      lastAttempt = { beforeIndex, afterIndex, sectionTop: top, sectionBottom: bottom, joinedEarlier, joinedLater, outcome: 'no-section' }
      return
    }
    if (bottom <= edge + EDGE_PAD || (top !== undefined && top >= bottom)) {
      lastAttempt = { beforeIndex, afterIndex, sectionTop: top, sectionBottom: bottom, joinedEarlier, joinedLater, outcome: 'no-section' }
      return
    }
    // Without a gutter behind the edge the art there may just be unsampled.
    // Only a known extent taller than the screen proves the section cannot fit.
    if (top === undefined && bottom - range.top <= usableHeight) {
      lastAttempt = { beforeIndex, afterIndex, sectionTop: top, sectionBottom: bottom, joinedEarlier, joinedLater, outcome: 'unsampled-top' }
      return
    }
    // A balloon over a fading panel can have a short band of white between its tail and the art.
    while (top !== undefined) {
      const earlier = sectionTop(beforeIndex - 1)
      const later = sectionBottom(afterIndex + 1)
      const previousGap = gapSize(beforeIndex)
      const nextGap = gapSize(afterIndex)
      const joinsEarlier = earlier !== undefined && previousGap <= joinLimit && bottom - earlier <= usableHeight
      const joinsLater = later !== undefined && nextGap <= joinLimit && later - top <= usableHeight
      if (joinsEarlier && (!joinsLater || previousGap <= nextGap)) {
        top = earlier
        beforeIndex--
        joinedEarlier++
      } else if (joinsLater) {
        bottom = later
        afterIndex++
        joinedLater++
      } else {
        break
      }
    }
    // If centering a small section would slice a following section at the leading edge,
    // join through it when the combined span still fits on screen.
    if (top !== undefined && bottom - top <= usableHeight) {
      const before = gaps[beforeIndex]
      const canPassEdge = Boolean(before && before.top <= edge + edgeSliver)
      while ((top + bottom - height) / 2 - start >= minStep) {
        const centeredBottom = (top + bottom + height) / 2
        let k = afterIndex
        while (gaps[k] && gaps[k].bottom < centeredBottom - EDGE_PAD) k++
        if (k === afterIndex) break
        const slicedBottom = sectionBottom(k)
        if (slicedBottom === undefined || slicedBottom <= centeredBottom - EDGE_PAD) break
        if (slicedBottom - top > usableHeight) break
        if (!canPassEdge && (top + slicedBottom - height) / 2 > edge) break
        joinedLater += k - afterIndex
        bottom = slicedBottom
        afterIndex = k
      }
    }
    const centered = top !== undefined && bottom - top <= usableHeight
    const next = centered
      ? (top + bottom - height) / 2
      : bottom + EDGE_PAD - height
    // Rows between the old bottom edge and the new top are never shown, so they must be gutter
    // (or at most a tiny trailing border sliver when stepping past a section that barely stuck out).
    const before = gaps[beforeIndex]
    const base = {
      beforeIndex,
      afterIndex,
      sectionTop: top,
      sectionBottom: bottom,
      beforeGap: before ? roundBand(before) : undefined,
      joinedEarlier,
      joinedLater,
      rawNext: Math.round(next * 10) / 10,
    }
    if (next <= edge) {
      lastAttempt = { ...base, outcome: centered ? 'centered' : 'tall-bottom' }
      return next
    }
    if (!before || before.top > edge + edgeSliver) {
      lastAttempt = { ...base, outcome: 'gap-guard' }
      return
    }
    if (next <= before.bottom) {
      lastAttempt = { ...base, outcome: centered ? 'centered' : 'tall-bottom' }
      return next
    }
    // A tall section starting below the old edge or peeking into the lower half starts at the top.
    if (before.bottom - EDGE_PAD >= start + minTallTopStep) {
      lastAttempt = { ...base, outcome: 'tall-top-after-gutter' }
      return before.bottom - EDGE_PAD
    }
    lastAttempt = { ...base, outcome: 'gap-guard' }
    return undefined
  }

  const sliver = Math.max(EDGE_PAD * 2, height * MAX_SLIVER_SHARE)
  const firstGap = gaps.findLastIndex((gap) => gap.top <= edge + EDGE_PAD)
  let usedNextSection = false
  let next = frame(firstGap)
  // A section ending just past the edge would barely move, so try framing the one after it first.
  // If advancing would skip unseen art beyond the trailing sliver, keep the shorter finish step
  // rather than falling back to an 85% jump partway into the next panel.
  if (next !== undefined && next - start < minStep) {
    const finish = next
    const finishAttempt = lastAttempt
    const after = gaps[firstGap + 1] ? frame(firstGap + 1, sliver) : undefined
    if (after !== undefined && after - start >= minStep) {
      usedNextSection = true
      next = after
    } else if (finish - start >= sliver) {
      lastAttempt = finishAttempt
      next = finish
    } else {
      usedNextSection = Boolean(gaps[firstGap + 1])
      next = undefined
    }
  }
  if (next === undefined) {
    emit?.({
      ...lastAttempt,
      outcome: lastAttempt.outcome,
      gaps: gaps.map(roundBand),
      range: roundBand(range),
      rangeStart,
      rangeEnd,
      firstGap,
      usedNextSection,
    })
    return
  }

  const target = direction > 0 ? next : -next - height
  const clamped = Math.max(0, Math.min(max, target))
  emit?.({
    ...lastAttempt,
    gaps: gaps.map(roundBand),
    range: roundBand(range),
    rangeStart,
    rangeEnd,
    firstGap,
    usedNextSection,
    returned: Math.round(clamped * 10) / 10,
  })
  return clamped
}
