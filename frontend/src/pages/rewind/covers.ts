import type { Draw } from './card'
import type { Rgb } from './flight/math'
import { css, mixRgb } from './flight/math'
import type { Palette } from './palette'

/** What hangs on the wall: covers, title cards and the ninja, drawn onto the engine's layers. */

export async function load(url: string): Promise<HTMLImageElement> {
  const img = new Image()
  // A picture from another host without permission would lock the canvas it is drawn on.
  if (!url.startsWith('/') && !url.startsWith('data:')) img.crossOrigin = 'anonymous'
  img.src = url
  await img.decode()
  return img
}

export const fill =
  (img: HTMLImageElement): Draw =>
  (g, w, h) => {
    const k = Math.max(w / img.naturalWidth, h / img.naturalHeight)
    const [iw, ih] = [img.naturalWidth * k, img.naturalHeight * k]
    g.drawImage(img, (w - iw) / 2, (h - ih) / 2, iw, ih)
  }

/** A series without a cover shows its title on a tinted card. */
export const titleCard =
  (text: string, tint: Rgb, pal: Palette): Draw =>
  (g, w, h) => {
    const ground = g.createLinearGradient(0, 0, 0, h)
    ground.addColorStop(0, css(mixRgb(pal.bg, tint, 0.56)))
    ground.addColorStop(1, css(mixRgb(pal.bg, tint, 0.26)))
    g.fillStyle = ground
    g.fillRect(0, 0, w, h)
    if (!text) return
    let size = w * 0.135
    let lines: string[]
    for (; ; size *= 0.94) {
      g.font = `700 ${size}px ${pal.display}`
      lines = ['']
      for (const word of text.split(' ')) {
        const line = lines[lines.length - 1]
        if (line && g.measureText(`${line} ${word}`).width > w * 0.8) lines.push(word)
        else lines[lines.length - 1] = line ? `${line} ${word}` : word
      }
      const fits = lines.length * size * 1.08 < h * 0.8 && lines.every((l) => g.measureText(l).width <= w * 0.8)
      if (fits || size < w * 0.04) break
    }
    g.fillStyle = css(pal.ink)
    g.textBaseline = 'top'
    lines.forEach((line, i) => g.fillText(line, w * 0.1, w * 0.1 + i * size * 1.08))
  }

/** The mascot on a tile of the wall. */
export const ninjaTile =
  (img: HTMLImageElement, pal: Palette): Draw =>
  (g, w, h) => {
    g.fillStyle = css(mixRgb(pal.bg, pal.brand, 0.3))
    g.fillRect(0, 0, w, h)
    middle(img)(g, w, h)
  }

/** The mascot alone, on nothing. */
export const middle =
  (img: HTMLImageElement): Draw =>
  (g, w, h) => {
    const z = w * 0.62
    g.drawImage(img, (w - z) / 2, (h - z) / 2, z, z)
  }

export const svgUrl = (svg: string): string => `data:image/svg+xml,${encodeURIComponent(svg)}`

/** Words are measured and drawn into the pictures, so their fonts have to be there first. */
export const loadFonts = (pal: Palette): Promise<unknown> =>
  Promise.all([
    ...[700, 800].map((w) => document.fonts.load(`${w} 40px ${pal.display}`).catch(() => {})),
    ...[600, 700].map((w) => document.fonts.load(`${w} 16px ${pal.body}`).catch(() => {})),
  ])
