import { createContext, useContext } from 'react'
import type { ConnectionTestKey } from '../../api/hooks'
import { SettingsPlaceContext } from './settingsPlace'

/** The service "Test all" is asking right now. */
export const TestingServiceContext = createContext<ConnectionTestKey | null>(null)

/** Whether the card stands as a row that opens in place. Read above its `SettingsSection`. */
export const useInFold = () => useContext(SettingsPlaceContext)?.as === 'fold'

/** Whether the card stands in a section of its tab at all, and not as a card of its own. */
export const useInPlace = () => useContext(SettingsPlaceContext) !== null
