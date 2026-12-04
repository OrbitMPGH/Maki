/**
 * Schedules `fn` right after the browser finishes painting the current frame, so geometry reads
 * hit an already-clean layout tree instead of forcing synchronous layout before FCP.
 */
export function afterPaint(fn: () => void): () => void {
  let timer = 0
  const raf = requestAnimationFrame(() => {
    timer = window.setTimeout(fn, 0)
  })
  return () => {
    cancelAnimationFrame(raf)
    window.clearTimeout(timer)
  }
}
