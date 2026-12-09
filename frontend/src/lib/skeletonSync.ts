const SKELETON = '.mantine-Skeleton-root, .reader-page-skeleton'

/**
 * A CSS animation's clock starts when its element mounts, so skeletons added later (a grid that
 * gains columns on resize, a list that grows) pulse out of step with the ones already there.
 * Pinning every skeleton pulse to the document timeline's origin puts them all on one phase.
 */
export function syncSkeletonPulses() {
  if (typeof CSSAnimation === 'undefined' || typeof document.getAnimations !== 'function') return
  let frame = 0
  const names = new Set<string>()
  const flush = () => {
    frame = 0
    const match = new Set(names)
    names.clear()
    // Read all running animations once, then pin them in one write pass so mounting many skeletons
    // together does not trigger repeated style recalculations across the document.
    const toPin: CSSAnimation[] = []
    for (const animation of document.getAnimations()) {
      if (!(animation instanceof CSSAnimation) || !match.has(animation.animationName)) continue
      const target = (animation.effect as KeyframeEffect | null)?.target
      if (target instanceof Element && target.matches(SKELETON) && animation.startTime !== 0) {
        toPin.push(animation)
      }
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
