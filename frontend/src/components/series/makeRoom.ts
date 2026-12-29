import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/** Ref for something that joins the page while it is being looked at: what stands below makes room for it. */
export const makeRoom = (el: HTMLElement | null) => {
  el?.animate(
    [
      { height: '0px', marginBlock: '0px', overflow: 'clip' },
      { height: `${el.offsetHeight}px`, overflow: 'clip' },
    ],
    { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS },
  )
}
