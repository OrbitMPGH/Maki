export function afterPaint(fn: () => void): () => void {
  let timer = 0
  const raf = requestAnimationFrame(() => { timer = window.setTimeout(fn, 0) })
  return () => { cancelAnimationFrame(raf); window.clearTimeout(timer) }
}
