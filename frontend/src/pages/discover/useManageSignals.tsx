import { useState } from 'react'
import { ManageSignalsModal } from './ManageSignalsModal'

export function useManageSignals() {
  const [manage, setManage] = useState<'titles' | 'anime' | null>(null)
  const [manageOpened, setManageOpened] = useState(false)
  if (manage !== null && !manageOpened) setManageOpened(true)
  const modal = manageOpened ? (<ManageSignalsModal opened={manage !== null} initialTab={manage ?? 'titles'} onClose={() => setManage(null)} />) : null
  return { open: setManage, modal }
}
