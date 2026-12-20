const TILE = 160
const KERNEL = 9
const COLUMNS = 3
export const SOFT_BLUR = 0.28
const shownScale = (scale: number) => Math.min(1, Math.max(0.05, Math.round(scale * 20) / 20))
const MIN_DETAIL = 1
interface Sums { sharp: [number, number]; kept: [number, number] }

function addTile(luma: Float32Array, size: number, sums: Sums) {
  const half = KERNEL >> 1
  for (let axis = 0; axis < 2; axis++) {
    for (let line = 0; line < size; line++) {
      const at = (i: number) => luma[axis === 0 ? i * size + line : line * size + i]
      let window = 0
      for (let k = -half; k <= half; k++) window += at(Math.min(size - 1, Math.max(0, k)))
      let previous = at(0)
      let previousBlur = window / KERNEL
      for (let i = 1; i < size; i++) {
        window += at(Math.min(size - 1, i + half)) - at(Math.max(0, i - half - 1))
        const value = at(i)
        const blur = window / KERNEL
        const step = Math.abs(value - previous)
        const blurStep = Math.abs(blur - previousBlur)
        sums.sharp[axis] += step
        sums.kept[axis] += Math.max(0, step - blurStep)
        previous = value
        previousBlur = blur
      }
    }
  }
}

export function measureBlur(image: HTMLImageElement, scale = 1): number | null {
  const shown = shownScale(scale)
  const width = Math.floor(image.naturalWidth * shown)
  const height = Math.floor(image.naturalHeight * shown)
  if (width < COLUMNS * 16 || height < 3 * 16) return null
  const rows = Math.max(3, Math.min(8, Math.round((height / width) * COLUMNS)))
  const size = Math.min(TILE, Math.floor(width / COLUMNS), Math.floor(height / rows))
  const canvas = document.createElement('canvas')
  canvas.width = size
  canvas.height = size
  const context = canvas.getContext('2d', { willReadFrequently: true })
  if (!context) return null
  context.imageSmoothingQuality = 'high'
  const sums: Sums = { sharp: [0, 0], kept: [0, 0] }
  const luma = new Float32Array(size * size)
  try {
    for (let row = 0; row < rows; row++) {
      for (let column = 0; column < COLUMNS; column++) {
        const y = Math.floor(((row + 0.5) * height) / rows - size / 2)
        const x = Math.floor(((column + 0.5) * width) / COLUMNS - size / 2)
        context.drawImage(image, x / shown, y / shown, size / shown, size / shown, 0, 0, size, size)
        const { data } = context.getImageData(0, 0, size, size)
        for (let i = 0; i < luma.length; i++) { luma[i] = (2 * data[i * 4] + 5 * data[i * 4 + 1] + data[i * 4 + 2]) / 8 }
        addTile(luma, size, sums)
      }
    }
  } catch { return null } finally { canvas.width = 0 }
  const pixels = rows * COLUMNS * size * size
  if (sums.sharp[0] / pixels < MIN_DETAIL && sums.sharp[1] / pixels < MIN_DETAIL) return null
  return Math.max(1 - sums.kept[0] / sums.sharp[0], 1 - sums.kept[1] / sums.sharp[1])
}
const CACHE_SIZE = 400
const scores = new Map<string, number | null>()
const scoreKey = (src: string, scale: number) => `${src}@${shownScale(scale)}`

export function isSoftPage(image: HTMLImageElement, src: string, scale: number): boolean {
  const key = scoreKey(src, scale)
  let score = scores.get(key)
  if (score === undefined) {
    if (!image.complete) return false
    score = image.naturalWidth === 0 ? null : measureBlur(image, scale)
    if (scores.size >= CACHE_SIZE) scores.delete(scores.keys().next().value!)
    scores.set(key, score)
  }
  return score !== null && score >= SOFT_BLUR
}

export function knownSoft(src: string, scale: number): boolean | undefined {
  const score = scores.get(scoreKey(src, scale))
  return score === undefined ? undefined : score !== null && score >= SOFT_BLUR
}
