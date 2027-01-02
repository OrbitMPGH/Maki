/** The open windows that hold work a change of page would drop. The last one opened is asked first. */
interface Asking {
  /** Whether it would lose something. */
  atRisk: () => boolean
  /** Asks, and runs `go` once the work may be dropped. */
  ask: (go: () => void) => void
}
const open: Asking[] = []

/** Registers a window; the returned function takes it out. */
export function holdsWork(asking: Asking): () => void {
  open.push(asking)
  return () => letGo(asking)
}

function letGo(asking: Asking) {
  const at = open.indexOf(asking)
  if (at >= 0) open.splice(at, 1)
}

/** Whether leaving the page now would drop what was typed in a window over it. */
export const workAtRisk = () => open.some((asking) => asking.atRisk())

/** Runs `go` once every window that would lose something has been asked about. */
export function leaveWindows(go: () => void) {
  const asking = open.findLast((each) => each.atRisk())
  if (!asking) return go()
  asking.ask(() => {
    // It has given up its work, though React may not have closed it yet.
    letGo(asking)
    leaveWindows(go)
  })
}
