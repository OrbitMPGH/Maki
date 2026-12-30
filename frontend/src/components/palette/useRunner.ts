import { useCallback, useRef, useState } from 'react'
import { errorText } from '../../api/errorText'
import { notifications } from '../../lib/toast'
import { useStableActions } from '../../lib/useStableActions'
import type { ActionDone } from './paletteActions'

const UNDO_MS = 8000

function tell({ did, name, cover, undo }: ActionDone) {
  if (undo) notifications.undo({ name, did, cover, onUndo: undo, autoClose: UNDO_MS })
  else notifications.show({ title: name, message: did, color: 'var(--ok)' })
}

/**
 * Runs one action at a time. When it worked, a toast says what it did and the window closes. When it didn't,
 * the window stays and says why, or a toast does if the window was closed meanwhile.
 */
export function useRunner(opened: boolean, opening: number, close: () => void) {
  const [busy, setBusy] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const running = useRef(false)
  const now = useStableActions({ at: () => (opened ? opening : null), close })

  const work = useCallback(
    async (key: string, run: () => Promise<ActionDone | void>) => {
      if (running.current) return
      running.current = true
      const at = now.at()
      setBusy(key)
      setFailure(null)
      try {
        const done = await run()
        if (done) tell(done)
        if (now.at() === at) now.close()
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
