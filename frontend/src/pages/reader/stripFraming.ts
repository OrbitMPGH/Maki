import { roundBand, type StripFramingTrace } from './adaptiveDebug'

export type StripBand = { top: number; bottom: number }

type Section = {
  top: number
  bottom: number
  knownTop: boolean
  knownBottom: boolean
}

const EDGE_PAD = 7
const MIN_GUTTER_SHARE = 0.025
const MAX_MIN_GUTTER_PX = 24
const MAX_JOIN_GUTTER_SHARE = 0.075
const NOISE_SPECK_PX = 8
const MIN_INTERIOR_OVERLAP_PX = 32
const MIN_INTERIOR_OVERLAP_SHARE = 0.06
const MIN_VIEWPORT_HEIGHT = MIN_INTERIOR_OVERLAP_PX * 2
const CANDIDATE_DEDUP_PX = 4
const MAX_CANDIDATES = 128
const MAX_TALL_SUBDIVISIONS = 16
const GRID_STEP_SHARE = 0.15
const TALL_COMFORT_STEP_SHARE = 0.85

// Separated cost scales (lexicographic hierarchy):
//   - Hard constraints: zero skipped protected rows; interior cuts keep >= 1 text-line overlap.
//   - Bisecting a fittable section or deeply slicing a brand-new tall panel underneath an earlier
//     section costs more than taking another step.
//   - Plans run all the way to the horizon (`W_TERMINAL_PER_H > W_STEP / 0.65`) so step 1 is
//     chosen from a genuine multi-step sequence rather than a greedy 1-step horizon discount.
//   - Blank viewport, splitting a tight balloon+panel group, micro-steps, tall cuts, and centering.
const W_STEP = 1000
const W_TERMINAL_PER_H = 1800
const TERMINAL_ZONE_SHARE = 0.5
const W_BISECT_FIT = 1400
const W_CUT_NEW_TALL = 1250
const NEW_TALL_SLICE_SHARE = 0.25
const W_BLANK = 900
const W_SPLIT_GROUP = 600
const W_MICRO_STEP = 420
const MICRO_STEP_SHARE = 0.35
const W_CUT_TALL = 280
const W_CUT_SEEN_TOP = 20
const W_TIGHT_EDGE = 40
const W_TALL_CROWD = 1500
const W_TALL_COMFORT = 800
const W_CENTER = 160
const W_TALL_WASTE = 500

export function mergeStripBands(bands: StripBand[]): StripBand[] {
  const merged: StripBand[] = []
  for (const band of bands.sort((a, b) => a.top - b.top)) {
    const last = merged.at(-1)
    if (last && band.top <= last.bottom + 1) last.bottom = Math.max(last.bottom, band.bottom)
    else merged.push({ ...band })
  }
  return merged
}

function filterGaps(bands: StripBand[], range: StripBand, minSize: number): StripBand[] {
  const out: StripBand[] = []
  for (const gap of bands) {
    if (gap.bottom <= range.top || gap.top >= range.bottom) continue
    if (gap.bottom - gap.top < minSize) continue
    const top = Math.max(range.top, gap.top)
    const bottom = Math.min(range.bottom, gap.bottom)
    if (bottom > top + 0.5) out.push({ top, bottom })
  }
  return out.sort((a, b) => a.top - b.top)
}

function extractSections(
  range: StripBand,
  gaps: StripBand[],
  rangeStart: number | undefined,
  rangeEnd: number | undefined,
): Section[] {
  const sections: Section[] = []
  let cursor = range.top
  for (const gap of gaps) {
    if (gap.top > cursor + 0.5) {
      sections.push({
        top: cursor,
        bottom: gap.top,
        knownTop: cursor > range.top + 0.5 || (rangeStart !== undefined && Math.abs(cursor - rangeStart) <= 1),
        knownBottom: true,
      })
    }
    cursor = Math.max(cursor, gap.bottom)
  }
  if (range.bottom > cursor + 0.5) {
    sections.push({
      top: cursor,
      bottom: range.bottom,
      knownTop: cursor > range.top + 0.5 || (rangeStart !== undefined && Math.abs(cursor - rangeStart) <= 1),
      knownBottom: rangeEnd !== undefined && Math.abs(range.bottom - rangeEnd) <= 1,
    })
  }
  return sections
}

/** True only when every point in `[a, b]` lies inside conservative skippable gutters. */
function isPureGap(a: number, b: number, skippableGaps: StripBand[]): boolean {
  if (b <= a + 0.5) return true
  let covered = a
  for (const gap of skippableGaps) {
    if (gap.bottom <= covered) continue
    if (gap.top > covered + 0.5) return false
    covered = Math.max(covered, gap.bottom)
    if (covered >= b - 0.5) return true
  }
  return covered >= b - 0.5
}

/** Furthest position `>= edge` reachable across conservative skippable gutters without skipping any protected row. */
function furthestSkippable(edge: number, skippableGaps: StripBand[]): number {
  let covered = edge
  for (const gap of skippableGaps) {
    if (gap.bottom <= covered) continue
    if (gap.top > covered + 0.5) break
    covered = Math.max(covered, gap.bottom)
  }
  return covered
}

function cutSectionAt(y: number, sections: Section[], pad = 2): Section | null {
  for (const section of sections) {
    if (y > section.top + pad && y < section.bottom - pad) return section
  }
  return null
}

function buildCandidates(
  start: number,
  height: number,
  limitTop: number,
  skippableGaps: StripBand[],
  sections: Section[],
): number[] {
  const usableHeight = height - EDGE_PAD * 2
  const raw = [start]
  const skipReach = furthestSkippable(start + height, skippableGaps)
  const add = (y: number) => {
    const clamped = Math.max(start, Math.min(limitTop, y))
    if (!Number.isFinite(clamped)) return
    raw.push(clamped)
    // If a candidate crosses a 1-row speck inside a gutter, also keep the non-skipping edge right before it.
    if (clamped > start + height && skipReach >= start + height && clamped > skipReach) {
      raw.push(Math.max(start, Math.min(limitTop, skipReach)))
    }
  }

  const realSections = sections.filter((section) => section.bottom - section.top > NOISE_SPECK_PX)

  for (let i = 0; i < realSections.length; i++) {
    const section = realSections[i]
    if (section.bottom <= start) continue
    if (section.top > limitTop + height) break
    if (section.knownTop) {
      add(section.top - EDGE_PAD)
      // Clean stop whose bottom edge sits right above this section so an earlier panel is not sliced into it.
      add(section.top - EDGE_PAD - height)
    }
    if (section.knownBottom) add(section.bottom + EDGE_PAD - height)
    if (section.knownTop && section.knownBottom && section.bottom - section.top <= usableHeight) {
      add((section.top + section.bottom - height) / 2)
      for (let j = i + 1; j < realSections.length; j++) {
        const end = realSections[j]
        if (!end.knownBottom || end.bottom - section.top > usableHeight) break
        add((section.top + end.bottom - height) / 2)
        add(section.top - EDGE_PAD)
        add(end.bottom + EDGE_PAD - height)
      }
    }
    // Pair the unseen tail of a tall section with the fittable panel right after it.
    if (section.bottom - section.top > usableHeight && section.knownBottom) {
      for (let j = i + 1; j < realSections.length; j++) {
        const end = realSections[j]
        if (!end.knownBottom) break
        const pairTop = end.bottom + EDGE_PAD - height
        if (pairTop < section.bottom - EDGE_PAD) {
          add(pairTop)
          if (end.bottom - section.bottom <= usableHeight) add((section.bottom + end.bottom - height) / 2)
        } else {
          break
        }
      }
      const len = section.bottom - section.top
      const overlap = Math.min(height * 0.5, Math.max(40, height * 0.12))
      const stepSpan = height - overlap
      if (stepSpan > 0 && len > height) {
        const pieces = Math.min(MAX_TALL_SUBDIVISIONS, Math.max(2, Math.ceil((len - overlap) / stepSpan)))
        const actualStep = (len - height) / (pieces - 1)
        for (let k = 1; k < pieces - 1; k++) {
          add(section.top + k * actualStep)
        }
      }
    }
  }

  const inTallArt = (y: number) => {
    const top = cutSectionAt(y, sections)
    const bot = cutSectionAt(y + height, sections)
    return Boolean(top && bot && top === bot)
  }
  const gridStep = height * GRID_STEP_SHARE
  if (gridStep > 0) {
    for (let y = start + gridStep; y < limitTop; y += gridStep) {
      if (inTallArt(y)) add(y)
    }
  }
  add(start + height * TALL_COMFORT_STEP_SHARE)
  add(limitTop)

  raw.sort((a, b) => a - b)
  let minSpacing = CANDIDATE_DEDUP_PX
  let dedup: number[] = []
  for (let pass = 0; pass < 6; pass++) {
    dedup = []
    for (const y of raw) {
      if (dedup.length === 0 || y - dedup[dedup.length - 1] > minSpacing) dedup.push(y)
    }
    if (dedup.at(-1)! < limitTop - 0.5) dedup.push(limitTop)
    if (dedup.length <= MAX_CANDIDATES) break
    minSpacing *= 2
  }
  return dedup
}

function interiorOverlap(height: number): number {
  return Math.max(MIN_INTERIOR_OVERLAP_PX, height * MIN_INTERIOR_OVERLAP_SHARE)
}

function transitionCost(
  prevY: number,
  nextY: number,
  height: number,
  skippableGaps: StripBand[],
  strictSections: Section[],
  sections: Section[],
): number {
  const usableHeight = height - EDGE_PAD * 2
  const delta = nextY - prevY
  if (delta <= CANDIDATE_DEDUP_PX) return Infinity

  // Hard constraint 1: never skip any row outside conservative skippable gutters.
  if (nextY > prevY + height && !isPureGap(prevY + height, nextY, skippableGaps)) {
    return Infinity
  }

  // Hard constraint 2: when the previous bottom edge cut inside a strict (non-skippable) section,
  // keep >= 1 text-line overlap unless `nextY` opens the section cleanly at its top edge.
  const prevBottomCut = cutSectionAt(prevY + height, strictSections)
  const minOverlap = interiorOverlap(height)
  if (
    prevBottomCut &&
    prevBottomCut.bottom - prevBottomCut.top > NOISE_SPECK_PX &&
    prevBottomCut.bottom > prevY + height + EDGE_PAD
  ) {
    const maxNextY = Math.min(prevY + height, Math.max(prevBottomCut.top - EDGE_PAD, prevY + height - minOverlap))
    if (nextY > maxNextY) return Infinity
  }

  let cost = W_STEP

  const topCut = cutSectionAt(nextY, sections)
  const botCut = cutSectionAt(nextY + height, sections)
  const isFittable = (section: Section) =>
    section.knownTop &&
    section.knownBottom &&
    section.bottom - section.top > NOISE_SPECK_PX &&
    section.bottom - section.top <= usableHeight

  if (topCut) {
    const alreadyFinished = topCut.bottom <= prevY + height + EDGE_PAD
    if (alreadyFinished) {
      cost += W_CUT_SEEN_TOP
    } else if (isFittable(topCut)) {
      cost += W_BISECT_FIT
    } else if (topCut.bottom - topCut.top > NOISE_SPECK_PX) {
      cost += W_CUT_TALL
    }
  } else {
    // Prefer EDGE_PAD breathing room above a section rather than hugging its exact border pixel.
    for (const section of sections) {
      if (section.bottom - section.top <= NOISE_SPECK_PX) continue
      if (nextY >= section.top - (EDGE_PAD - 1) && nextY <= section.top + 2) {
        cost += W_TIGHT_EDGE
        break
      }
    }
  }
  const joinLimit = height * MAX_JOIN_GUTTER_SHARE
  let visLen = 0
  let visTop = Infinity
  let visBottom = -Infinity
  let focusTop = Infinity
  let focusBottom = -Infinity
  let firstNewIdx = -1
  let hasSectionAboveBotCut = false
  for (let i = 0; i < sections.length; i++) {
    const section = sections[i]
    if (section.bottom - section.top <= NOISE_SPECK_PX) continue
    if (section.bottom <= nextY || section.top >= nextY + height) continue
    const lo = Math.max(nextY, section.top)
    const hi = Math.min(nextY + height, section.bottom)
    visLen += hi - lo
    if (lo < visTop) visTop = lo
    if (hi > visBottom) visBottom = hi
    if (botCut && section !== botCut && section.bottom <= botCut.top + 1) {
      hasSectionAboveBotCut = true
    }
    // Center newly revealed sections rather than pulling back over already-finished panels.
    if (section.bottom > prevY + height + EDGE_PAD) {
      if (firstNewIdx < 0) firstNewIdx = i
      if (lo < focusTop) focusTop = lo
      if (hi > focusBottom) focusBottom = hi
    }
  }
  // Keep a tightly attached balloon visible above the first new section inside the centering box.
  for (let i = firstNewIdx - 1; i >= 0; i--) {
    const prev = sections[i]
    const next = sections[i + 1]
    if (prev.bottom - prev.top <= NOISE_SPECK_PX) continue
    if (next.top - prev.bottom > joinLimit || prev.top < nextY - EDGE_PAD) break
    focusTop = Math.min(focusTop, Math.max(nextY, prev.top))
  }

  if (botCut) {
    if (isFittable(botCut)) {
      cost += W_BISECT_FIT
    } else if (botCut.bottom - botCut.top > NOISE_SPECK_PX) {
      if (hasSectionAboveBotCut) {
        const sliceShare = (nextY + height - botCut.top) / (height * NEW_TALL_SLICE_SHARE)
        cost += W_CUT_TALL + W_CUT_NEW_TALL * Math.min(1, Math.max(0, sliceShare))
      } else {
        cost += W_CUT_TALL
      }
    }
    // Prefer aligning a tall section cleanly to the top rather than leaving empty gutter above it.
    if (!topCut && !hasSectionAboveBotCut && botCut.top > nextY + EDGE_PAD) {
      cost += W_TALL_WASTE * ((botCut.top - EDGE_PAD - nextY) / height)
    }
  } else {
    for (const section of sections) {
      if (section.bottom - section.top <= NOISE_SPECK_PX) continue
      if (nextY + height <= section.bottom + (EDGE_PAD - 1) && nextY + height >= section.bottom - 2) {
        cost += W_TIGHT_EDGE
        break
      }
    }
    // Prefer aligning a tall section's end cleanly to the bottom rather than overshooting into empty gutter.
    if (topCut && topCut.bottom > prevY + height + EDGE_PAD && visBottom < nextY + height - EDGE_PAD) {
      cost += W_TALL_WASTE * ((nextY + height - EDGE_PAD - visBottom) / height)
    }
  }

  // Penalize splitting a tightly coupled balloon+panel pair (separated by <= 7.5% gap) that fits together.
  for (let i = 0; i < sections.length - 1; i++) {
    const a = sections[i]
    const b = sections[i + 1]
    if (a.bottom - a.top <= NOISE_SPECK_PX || b.bottom - b.top <= NOISE_SPECK_PX) continue
    if (b.top - a.bottom > joinLimit || b.bottom - a.top > usableHeight) continue
    const splitsTop = nextY >= a.bottom - 2 && nextY <= b.top + 2
    const splitsBot = nextY + height >= a.bottom - 2 && nextY + height <= b.top + 2
    if (splitsTop || splitsBot) cost += W_SPLIT_GROUP
  }

  if (visLen < 20) {
    cost += W_BLANK
  } else {
    const viewMid = nextY + height / 2
    const boxMid = Number.isFinite(focusTop) ? (focusTop + focusBottom) / 2 : (visTop + visBottom) / 2
    const centerErr = Math.abs(boxMid - viewMid) / (height / 2)
    cost += W_CENTER * centerErr * centerErr
  }

  const share = delta / height
  if (share < MICRO_STEP_SHARE) {
    const deficit = (MICRO_STEP_SHARE - share) / MICRO_STEP_SHARE
    cost += W_MICRO_STEP * deficit * deficit
  }

  if (topCut && botCut && topCut === botCut) {
    cost += share > TALL_COMFORT_STEP_SHARE
      ? W_TALL_CROWD * (share - TALL_COMFORT_STEP_SHARE)
      : W_TALL_COMFORT * (TALL_COMFORT_STEP_SHARE - share)
  }

  return cost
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
  cutBands?: StripBand[],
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

  if (!Number.isFinite(height) || height <= MIN_VIEWPORT_HEIGHT) {
    emit?.({ outcome: 'no-coverage' })
    return
  }

  if (!range) {
    emit?.({ outcome: 'no-coverage' })
    return
  }

  const firstEdge = direction > 0 ? stripStart : stripEnd === undefined ? undefined : -stripEnd
  const lastEdge = direction > 0 ? stripEnd : stripStart === undefined ? undefined : -stripStart
  const rangeStart = firstEdge !== undefined && firstEdge >= range.top - 1 ? firstEdge : undefined
  const rangeEnd = lastEdge !== undefined && lastEdge <= range.bottom + 1 ? lastEdge : undefined
  const minGutter = Math.max(EDGE_PAD * 2, Math.min(MAX_MIN_GUTTER_PX, height * MIN_GUTTER_SHARE))
  const skippableGaps = filterGaps(gutters.map(orient), range, minGutter)
  const cutGaps = cutBands ? filterGaps(cutBands.map(orient), range, minGutter) : skippableGaps
  const strictSections = extractSections(range, skippableGaps, rangeStart, rangeEnd)
  const sections = cutBands ? extractSections(range, cutGaps, rangeStart, rangeEnd) : strictSections
  const usableHeight = height - EDGE_PAD * 2
  const maxTop = direction > 0 ? max : -height
  const limitTop = Math.min(maxTop, range.bottom - height)

  const baseTrace = {
    gaps: skippableGaps.map(roundBand),
    cutGaps: cutBands ? cutGaps.map(roundBand) : undefined,
    range: roundBand(range),
    rangeStart,
    rangeEnd,
  }

  if (limitTop <= start + CANDIDATE_DEDUP_PX) {
    emit?.({ ...baseTrace, outcome: 'no-section' })
    return
  }

  // If coverage ends before the strip end and has not yet reached far enough to frame the first
  // unseen section (or its top edge is still unsampled), return undefined so the caller sync-samples first.
  if (rangeEnd === undefined) {
    const firstUnseen = sections.find((section) => section.bottom > edge + EDGE_PAD && section.bottom - section.top > NOISE_SPECK_PX)
    if (!firstUnseen) {
      emit?.({ ...baseTrace, outcome: 'no-section' })
      return
    }
    if (rangeStart === undefined && firstUnseen.top <= range.top + 1 && !firstUnseen.knownTop && range.top > start + EDGE_PAD) {
      emit?.({ ...baseTrace, outcome: 'no-section' })
      return
    }
    const firstUnseenFits = firstUnseen.knownBottom
      ? firstUnseen.bottom - firstUnseen.top <= usableHeight
      : range.bottom - firstUnseen.top <= usableHeight
    const neededBottom = firstUnseenFits
      ? firstUnseen.top + usableHeight
      : Math.max(firstUnseen.top, edge - interiorOverlap(height)) + usableHeight
    if (range.bottom < neededBottom) {
      emit?.({ ...baseTrace, outcome: 'no-section' })
      return
    }
  }

  const candidates = buildCandidates(start, height, limitTop, skippableGaps, sections)
  const count = candidates.length
  const dp = new Float64Array(count).fill(Infinity)
  const parent = new Int32Array(count).fill(-1)
  const firstStep = new Int32Array(count).fill(-1)
  dp[0] = 0

  for (let i = 0; i < count; i++) {
    if (!Number.isFinite(dp[i])) continue
    const reach = furthestSkippable(candidates[i] + height, skippableGaps)
    for (let j = i + 1; j < count; j++) {
      if (candidates[j] > reach + 0.5) break
      const stepCost = transitionCost(candidates[i], candidates[j], height, skippableGaps, strictSections, sections)
      if (!Number.isFinite(stepCost)) continue
      const total = dp[i] + stepCost
      if (total < dp[j]) {
        dp[j] = total
        parent[j] = i
        firstStep[j] = i === 0 ? j : firstStep[i]
      }
    }
  }

  let bestTotal = Infinity
  let bestEnd = -1
  let bestFirst = -1
  const horizonBottom = limitTop + height
  const terminalZone = height * TERMINAL_ZONE_SHARE
  let anyInTerminalZone = false
  for (let j = 1; j < count; j++) {
    if (!Number.isFinite(dp[j])) continue
    const frontier = furthestSkippable(candidates[j] + height, skippableGaps)
    if (horizonBottom - frontier <= terminalZone) {
      anyInTerminalZone = true
      break
    }
  }
  for (let j = 1; j < count; j++) {
    if (!Number.isFinite(dp[j])) continue
    // Measure remaining distance from past any conservative skippable gutter at the bottom of
    // stop `j`, matching the transition no-skip constraint without crediting non-skippable cut bands.
    const frontier = furthestSkippable(candidates[j] + height, skippableGaps)
    const remaining = Math.max(0, horizonBottom - frontier)
    if (anyInTerminalZone && remaining > terminalZone) continue
    const total = dp[j] + W_TERMINAL_PER_H * (remaining / height)
    if (total < bestTotal) {
      bestTotal = total
      bestEnd = j
      bestFirst = firstStep[j]
    }
  }

  if (bestFirst < 0) {
    emit?.({ ...baseTrace, candidateCount: count, outcome: 'gap-guard' })
    return
  }

  const next = candidates[bestFirst]
  const target = direction > 0 ? next : -next - height
  const clamped = Math.max(0, Math.min(max, target))

  if (emit) {
    const planSteps: number[] = []
    for (let k = bestEnd; k > 0; k = parent[k]) {
      const stepTarget = direction > 0 ? candidates[k] : -candidates[k] - height
      planSteps.push(Math.round(Math.max(0, Math.min(max, stepTarget)) * 10) / 10)
    }
    planSteps.reverse()
    emit({
      ...baseTrace,
      rawNext: Math.round(next * 10) / 10,
      returned: Math.round(clamped * 10) / 10,
      candidateCount: count,
      planSteps,
      chosenCost: Math.round(bestTotal),
      outcome: 'dp-plan',
    })
  }

  return clamped
}
