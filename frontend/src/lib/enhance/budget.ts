export function enhanceBudget(): number {
  const memory = (navigator as { deviceMemory?: number }).deviceMemory
  const coarse = typeof matchMedia === 'function' && matchMedia('(pointer: coarse)').matches
  const pages = coarse || (memory !== undefined && memory <= 4) ? 4 : 8
  const dpr = globalThis.devicePixelRatio || 1
  return pages * Math.round(screen.width * dpr) * Math.round(screen.height * dpr)
}
