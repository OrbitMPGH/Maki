import { useEffect } from 'react'
import { useUiSettings } from '../api/hooks'
import { setCardProgress } from '../lib/cardProgress'

export function CardProgressSync() {
  const { data: ui } = useUiSettings()
  const chosen = ui?.cardProgress ?? 'auto'
  const mode = chosen === 'auto' ? (ui?.cardProgressAuto ?? 'downloads') : chosen
  useEffect(() => setCardProgress(mode), [mode])
  return null
}
