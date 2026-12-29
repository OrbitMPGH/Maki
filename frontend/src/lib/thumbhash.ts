/**
 * @license
 * Decoder ported from https://github.com/evanw/thumbhash and trimmed to what a placeholder needs.
 *
 * Copyright (c) 2023 Evan Wallace
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */
import type { CSSProperties } from 'react'

function decodeBase64(text: string): Uint8Array {
  const binary = atob(text)
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i)
  return bytes
}

function approximateAspectRatio(hash: Uint8Array): number {
  const header = hash[3]
  const hasAlpha = hash[2] & 0x80
  const isLandscape = hash[4] & 0x80
  const lx = isLandscape ? (hasAlpha ? 5 : 7) : header & 7
  const ly = isLandscape ? header & 7 : hasAlpha ? 5 : 7
  return lx / ly
}

/** Null for a hash too short for the coefficients its header promises, or with a zero side. */
function thumbHashToRgba(hash: Uint8Array): { w: number; h: number; rgba: Uint8Array } | null {
  if (hash.length < 5) return null
  const { PI, min, max, cos, round } = Math
  const header24 = hash[0] | (hash[1] << 8) | (hash[2] << 16)
  const header16 = hash[3] | (hash[4] << 8)
  const lDc = (header24 & 63) / 63
  const pDc = ((header24 >> 6) & 63) / 31.5 - 1
  const qDc = ((header24 >> 12) & 63) / 31.5 - 1
  const lScale = ((header24 >> 18) & 31) / 31
  const hasAlpha = header24 >> 23
  const pScale = ((header16 >> 3) & 63) / 63
  const qScale = ((header16 >> 9) & 63) / 63
  const isLandscape = header16 >> 15
  const lx = max(3, isLandscape ? (hasAlpha ? 5 : 7) : header16 & 7)
  const ly = max(3, isLandscape ? header16 & 7 : hasAlpha ? 5 : 7)
  const aDc = hasAlpha ? (hash[5] & 15) / 15 : 1
  const aScale = (hash[5] >> 4) / 15

  // Saturation is boosted 1.25x to make up for quantization.
  const acStart = hasAlpha ? 6 : 5
  let acIndex = 0
  const decodeChannel = (nx: number, ny: number, scale: number) => {
    const ac: number[] = []
    for (let cy = 0; cy < ny; cy++) {
      for (let cx = cy ? 0 : 1; cx * ny < nx * (ny - cy); cx++) {
        ac.push((((hash[acStart + (acIndex >> 1)] >> ((acIndex & 1) << 2)) & 15) / 7.5 - 1) * scale)
        acIndex++
      }
    }
    return ac
  }
  const lAc = decodeChannel(lx, ly, lScale)
  const pAc = decodeChannel(3, 3, pScale * 1.25)
  const qAc = decodeChannel(3, 3, qScale * 1.25)
  const aAc = hasAlpha ? decodeChannel(5, 5, aScale) : []
  if (hash.length < acStart + ((acIndex + 1) >> 1)) return null

  const ratio = approximateAspectRatio(hash)
  const w = round(ratio > 1 ? 32 : 32 * ratio)
  const h = round(ratio > 1 ? 32 / ratio : 32)
  if (!(w >= 1 && h >= 1)) return null

  const rgba = new Uint8Array(w * h * 4)
  const nxMax = max(lx, hasAlpha ? 5 : 3)
  const nyMax = max(ly, hasAlpha ? 5 : 3)
  // Precompute cosine tables once per column/row instead of per pixel.
  const fxTable = new Float64Array(w * nxMax)
  const piOverW = PI / w
  for (let x = 0; x < w; x++) {
    const base = x * nxMax
    const angle = piOverW * (x + 0.5)
    for (let cx = 0; cx < nxMax; cx++) fxTable[base + cx] = cos(angle * cx)
  }
  const fy2 = new Float64Array(nyMax)
  const piOverH = PI / h

  // Collapse the cy loop per row into per-cx weights so the inner x loop is a short dot product.
  const lRow = new Float64Array(lx)
  const pRow = new Float64Array(3)
  const qRow = new Float64Array(3)
  const aRow = hasAlpha ? new Float64Array(5) : null

  for (let y = 0, i = 0; y < h; y++) {
    const angleY = piOverH * (y + 0.5)
    for (let cy = 0; cy < nyMax; cy++) fy2[cy] = cos(angleY * cy) * 2

    lRow.fill(0)
    for (let cy = 0, j = 0; cy < ly; cy++) {
      const f2 = fy2[cy]
      for (let cx = cy ? 0 : 1; cx * ly < lx * (ly - cy); cx++, j++) lRow[cx] += lAc[j] * f2
    }

    pRow.fill(0)
    qRow.fill(0)
    for (let cy = 0, j = 0; cy < 3; cy++) {
      const f2 = fy2[cy]
      for (let cx = cy ? 0 : 1; cx < 3 - cy; cx++, j++) {
        pRow[cx] += pAc[j] * f2
        qRow[cx] += qAc[j] * f2
      }
    }

    if (aRow) {
      aRow.fill(0)
      for (let cy = 0, j = 0; cy < 5; cy++) {
        const f2 = fy2[cy]
        for (let cx = cy ? 0 : 1; cx < 5 - cy; cx++, j++) aRow[cx] += aAc[j] * f2
      }
    }

    for (let x = 0; x < w; x++, i += 4) {
      const base = x * nxMax
      let l = lDc
      for (let cx = 0; cx < lx; cx++) l += lRow[cx] * fxTable[base + cx]

      const fx0 = fxTable[base]
      const fx1 = fxTable[base + 1]
      const fx2 = fxTable[base + 2]
      const p = pDc + pRow[0] * fx0 + pRow[1] * fx1 + pRow[2] * fx2
      const q = qDc + qRow[0] * fx0 + qRow[1] * fx1 + qRow[2] * fx2

      let a = aDc
      if (aRow) {
        a +=
          aRow[0] * fx0 +
          aRow[1] * fx1 +
          aRow[2] * fx2 +
          aRow[3] * fxTable[base + 3] +
          aRow[4] * fxTable[base + 4]
      }

      const b = l - (2 / 3) * p
      const r = (3 * l - b + q) / 2
      const g = r - q
      rgba[i] = max(0, 255 * min(1, r))
      rgba[i + 1] = max(0, 255 * min(1, g))
      rgba[i + 2] = max(0, 255 * min(1, b))
      rgba[i + 3] = max(0, 255 * min(1, a))
    }
  }
  return { w, h, rgba }
}

const CRC_TABLE = new Int32Array([
  0, 498536548, 997073096, 651767980, 1994146192, 1802195444, 1303535960, 1342533948, -306674912, -267414716,
  -690576408, -882789492, -1687895376, -2032938284, -1609899400, -1111625188,
])

const PNG_HEADER_FIXED = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82]
const PNG_TAIL_FIXED = [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130]
const B64_CHUNK = 0x1000

/** An uncompressed PNG, written by hand so no canvas is needed. */
function rgbaToDataUrl(w: number, h: number, rgba: Uint8Array): string {
  const row = w * 4 + 1
  const idat = 6 + h * (5 + row)
  const total = 41 + idat + 16
  const bytes = new Uint8Array(total)
  bytes.set(PNG_HEADER_FIXED, 0)
  bytes[18] = w >> 8
  bytes[19] = w & 255
  bytes[22] = h >> 8
  bytes[23] = h & 255
  bytes[24] = 8
  bytes[25] = 6
  bytes[33] = idat >>> 24
  bytes[34] = (idat >> 16) & 255
  bytes[35] = (idat >> 8) & 255
  bytes[36] = idat & 255
  bytes[37] = 73
  bytes[38] = 68
  bytes[39] = 65
  bytes[40] = 84
  bytes[41] = 120
  bytes[42] = 1

  let pos = 43
  let a = 1
  let b = 0
  const rowPixels = row - 1
  for (let y = 0, i = 0; y < h; y++) {
    bytes[pos++] = y + 1 < h ? 0 : 1
    bytes[pos++] = row & 255
    bytes[pos++] = row >> 8
    bytes[pos++] = ~row & 255
    bytes[pos++] = (row >> 8) ^ 255
    bytes[pos++] = 0
    b += a
    const end = i + rowPixels
    for (; i < end; i++) {
      const u = rgba[i]
      bytes[pos++] = u
      a += u
      b += a
    }
    a %= 65521
    b %= 65521
  }
  bytes[pos++] = b >> 8
  bytes[pos++] = b & 255
  bytes[pos++] = a >> 8
  bytes[pos++] = a & 255
  // 4-byte IDAT CRC filled below, followed by the IEND chunk.
  bytes.set(PNG_TAIL_FIXED, pos + 4)

  const writeCrc = (start: number, chunkEnd: number) => {
    let c = ~0
    for (let i = start; i < chunkEnd; i++) {
      c ^= bytes[i]
      c = (c >>> 4) ^ CRC_TABLE[c & 15]
      c = (c >>> 4) ^ CRC_TABLE[c & 15]
    }
    c = ~c
    bytes[chunkEnd] = c >>> 24
    bytes[chunkEnd + 1] = (c >> 16) & 255
    bytes[chunkEnd + 2] = (c >> 8) & 255
    bytes[chunkEnd + 3] = c & 255
  }
  writeCrc(12, 29)
  writeCrc(37, 41 + idat)

  let binary = ''
  for (let i = 0; i < total; i += B64_CHUNK) {
    const end = i + B64_CHUNK < total ? i + B64_CHUNK : total
    binary += String.fromCharCode.apply(null, bytes.subarray(i, end) as unknown as number[])
  }
  return 'data:image/png;base64,' + btoa(binary)
}

interface DecodedEntry {
  url: string | null
  style: CSSProperties | undefined
}

/** Decoded placeholders by hash. A Discover page holds a few hundred; the cap only stops endless browsing from growing it. */
const decoded = new Map<string, DecodedEntry>()
const MAX_DECODED = 800

function decodeEntry(hash: string): DecodedEntry {
  const hit = decoded.get(hash)
  if (hit !== undefined) {
    decoded.delete(hash)
    decoded.set(hash, hit)
    return hit
  }
  let url: string | null
  try {
    const decodedHash = thumbHashToRgba(decodeBase64(hash))
    url = decodedHash ? rgbaToDataUrl(decodedHash.w, decodedHash.h, decodedHash.rgba) : null
  } catch {
    url = null
  }
  const entry: DecodedEntry = {
    url,
    style: url ? { backgroundImage: `url("${url}")`, backgroundSize: 'cover', backgroundPosition: 'center' } : undefined,
  }
  if (decoded.size >= MAX_DECODED) {
    const oldest = decoded.keys().next().value
    if (oldest !== undefined) decoded.delete(oldest)
  }
  decoded.set(hash, entry)
  return entry
}

/**
 * Paints the ThumbHash as an element's own background, so an `<img>` shows the blurred cover until
 * its image loads over it.
 */
export function thumbHashStyle(hash: string | null | undefined): CSSProperties | undefined {
  if (!hash) return undefined
  return decodeEntry(hash).style
}

/**
 * The ThumbHash of an own cover. The server sends it behind the `#` of the cover's address
 * (`SeriesDto.CoverUrlFor`), so whoever has the address has the blur. Null for any other address, and
 * for a cover nobody has read yet.
 */
export function coverBlur(url: string | null | undefined): string | null {
  const at = url?.startsWith('/api/v1/mediacover/') ? url.indexOf('#') : -1
  return at < 0 ? null : url!.slice(at + 1).replaceAll('-', '+').replaceAll('_', '/')
}

/** The frame of an own cover while its picture is on the way. */
export function coverWaitStyle(url: string | null | undefined): CSSProperties | undefined {
  return thumbHashStyle(coverBlur(url))
}
