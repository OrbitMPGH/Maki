import { reduceMotion } from './a11yPrefs'

export function scrollBehavior(): ScrollBehavior { return typeof window !== 'undefined' && reduceMotion() ? 'auto' : 'smooth' }
