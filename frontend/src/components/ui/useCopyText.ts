import { useCallback, useEffect, useRef, useState } from 'react'
import { errToast } from '../../lib/toast'
import { t as now } from '@lingui/core/macro'
import { copyText } from '../../lib/clipboard'

export function useCopyText(timeout = 1500) {
  const [copied, setCopied] = useState(false)
  const timer = useRef<number | undefined>(undefined)
  useEffect(() => () => window.clearTimeout(timer.current), [])
  const copy = useCallback(
    async (text: string) => {
      const ok = await copyText(text)
      window.clearTimeout(timer.current)
      setCopied(ok)
      if (ok) timer.current = window.setTimeout(() => setCopied(false), timeout)
      else
        errToast(now`Could not copy to the clipboard. Select the text and copy it by hand.`)
      return ok
    },
    [timeout],
  )
  return { copied, copy }
}
