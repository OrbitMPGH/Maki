import { useCallback, useRef, useState } from 'react'
import { errorText } from '../../api/errorText'
import { notifications } from '../../lib/toast'
import { useStableActions } from '../../lib/useStableActions'
import type { ActionDone } from './paletteActions'
import type { Press } from './rows'

const UNDO_MS = 8000

type Link = Extract<Press, { to: string }>

/**
 * Does something that takes a moment, with the row's own sign of it. A link it answers with is opened,
 * unless the window was closed meanwhile.
 */
export type Work = (key: string, run: () => Promise<ActionDone | Link | void>) => void

function tell({ did, name, cover, undo }: ActionDone) {
  if (undo) notifications.undo({ name, did, cover, onUndo: undo, autoClose: UNDO_MS })
  else notifications.show({ title: name, message: did, color: 'var(--ok)' })
}

/**
 * Runs one action at a time. When it worked, a toast says what it did and the window closes. When it didn't,
 * the window stays and says why, or a toast does if the window was closed meanwhile.
 */
export function useRunner(opened: boolean, opening: number, close: () => void, go: (link: Link) => void) {
  const [busy, setBusy] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const running = useRef(false)
  const now = useStableActions({ at: () => (opened ? opening : null), close, go })

  const work = useCallback(
    async (key: string, run: () => Promise<ActionDone | Link | void>) => {
      if (running.current) return
      running.current = true
      const at = now.at()
      setBusy(key)
      setFailure(null)
      try {
        const done = await run()
        const here = now.at() === at
        if (done && 'to' in done) {
          if (here) now.go(done)
          return
        }
        if (done) tell(done)
        if (here) now.close()
      } catch (error) {
        const why = errorText(error)
        if (now.at() === at) setFailure(why)
        else notifications.show({ message: why, color: 'var(--danger)' })
      } finally {
        running.current = false
        setBusy(null)
      }
    },
    [now],
  )
  const forget = useCallback(() => setFailure(null), [])
  return { busy, failure, work, forget }
}
