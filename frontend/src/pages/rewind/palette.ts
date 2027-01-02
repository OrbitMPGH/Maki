import { ACCENTS } from '../../theme-context'
import type { Rgb } from './flight/math'
import { clamp, mixRgb } from './flight/math'

/** The colours the pictures are drawn in, read off the stage so they follow the reader's accent. */
export interface Palette {
  brand: Rgb
  /** What is printed on the accent: its own dark ink. */
  deep: Rgb
  bg: Rgb
  ink: Rgb
  pale: Rgb
  onMid: Rgb
  /** A cover printed on the accent, dark end and light end, and the same on the dark ink. */
  printLo: Rgb
  printHi: Rgb
  nightLo: Rgb
  nightHi: Rgb
  /** Grounds for the covers of series that have none. */
  tints: Rgb[]
  display: string
  body: string
}

const pixel = () => {
  const canvas = document.createElement('canvas')
  canvas.width = 1
  canvas.height = 1
  return canvas.getContext('2d', { willReadFrequently: true })
}

/** Any CSS colour as red, green and blue, read back from a pixel so tokens and color-mix() work too. */
export function colourReader(stage: HTMLElement): (value: string) => Rgb {
  const g = pixel()
  return (value) => {
    if (!g) return [0, 0, 0]
    const probe = document.createElement('i')
    probe.hidden = true
    probe.style.color = value
    stage.append(probe)
    g.fillStyle = getComputedStyle(probe).color
    probe.remove()
    g.fillRect(0, 0, 1, 1)
    const [r, green, b] = g.getImageData(0, 0, 1, 1).data
    return [r, green, b]
  }
}

const light = ([r, g, b]: Rgb) => (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255

export function readPalette(stage: HTMLElement): Palette {
  const rgb = colourReader(stage)
  const brand = rgb('var(--brand)')
  const on = rgb('var(--brand-on)')
  // Half the accents put white on their fill. Whole pages in the accent need a dark ink on every one of them.
  const deep = light(on) > 0.4 ? mixRgb([9, 7, 12], brand, 0.13) : on
  const bg = rgb('var(--app-bg)')
  const ink = rgb('var(--ink-hi)')
  const white: Rgb = [255, 255, 255]
  const style = getComputedStyle(stage)
  return {
    brand,
    deep,
    bg,
    ink,
    pale: mixRgb(brand, white, 0.55),
    onMid: mixRgb(brand, deep, 0.24),
    printLo: mixRgb(deep, brand, 0.02),
    printHi: mixRgb(deep, brand, 0.62),
    nightLo: mixRgb(deep, brand, 0.3),
    nightHi: mixRgb(brand, white, 0.35),
    tints: ['indigo', 'plum', 'teal', 'amber', 'emerald', 'vermilion', 'rose'].flatMap((id) => {
      const accent = ACCENTS.find((a) => a.id === id)
      return accent ? [rgb(accent.swatch)] : []
    }),
    display: style.getPropertyValue('--font-display').trim() || 'sans-serif',
    body: style.fontFamily || 'sans-serif',
  }
}

/** The main colour of a cover at one lightness, as "r g b" text for --ground-tint, or null for one without colour. */
export function coverTone(img: CanvasImageSource): Rgb | null {
  const canvas = document.createElement('canvas')
  canvas.width = 24
  canvas.height = 36
  const g = canvas.getContext('2d', { willReadFrequently: true })
  if (!g) return null
  g.drawImage(img, 0, 0, 24, 36)
  const data = g.getImageData(0, 0, 24, 36).data
  const all = [0, 0, 0]
  let total = 0
  for (let i = 0; i < data.length; i += 4) {
    const max = Math.max(data[i], data[i + 1], data[i + 2]) / 255
    const min = Math.min(data[i], data[i + 1], data[i + 2]) / 255
    const l = (max + min) / 2
    const s = max === min ? 0 : (max - min) / (1 - Math.abs(2 * l - 1))
    const weight = s * s * Math.max(0, 1 - Math.abs(l - 0.5) * 1.8)
    for (let j = 0; j < 3; j++) all[j] += data[i + j] * weight
    total += weight
  }
  if (total < 24 * 36 * 0.03) return null
  const mean = all.map((v) => v / total)
  const k = 140 / Math.max(1, (Math.max(...mean) + Math.min(...mean)) / 2)
  return [clamp(mean[0] * k, 0, 255), clamp(mean[1] * k, 0, 255), clamp(mean[2] * k, 0, 255)]
}
