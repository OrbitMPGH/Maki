import type { ReactNode } from 'react'
import { MotionConfig } from 'motion/react'
import { useReduceMotion } from '../lib/a11yPrefs'

/** Every motion/react animation follows reduced motion, the OS setting or the one in Settings. */
export function AppMotionConfig({ children }: { children: ReactNode }) {
  return <MotionConfig reducedMotion={useReduceMotion() ? 'always' : 'user'}>{children}</MotionConfig>
}
