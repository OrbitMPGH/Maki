const SKELETON = '.mantine-Skeleton-root, .reader-page-skeleton'

export function syncSkeletonPulses() {
  if (typeof CSSAnimation === 'undefined' || typeof document.getAnimations !== 'function') return
  let frame = 0
  const names = new Set<string>()
  const flush = () => {
    frame = 0
    const match = new Set(names)
    names.clear()
    const toPin: CSSAnimation[] = []
    for (const animation of document.getAnimations()) {
      if (!(animation instanceof CSSAnimation) || !match.has(animation.animationName)) continue
      const target = (animation.effect as KeyframeEffect | null)?.target
      if (target instanceof Element && target.matches(SKELETON) && animation.startTime !== 0) { toPin.push(animation) }
    }
    for (const animation of toPin) animation.startTime = 0
  }
  document.addEventListener('animationstart', (e) => {
    const el = e.target
    if (!(el instanceof Element) || !el.matches(SKELETON)) return
    names.add(e.animationName)
    if (frame === 0) frame = requestAnimationFrame(flush)
  })
}
