import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'

/** Mirrors the labels the old monitor Select carried, so the toast after a change still matches. */
export const MONITOR_OPTIONS = [
  { value: 'All', label: msg`All chapters` },
  { value: 'Smart', label: msg`Smart` },
  { value: 'MainOnly', label: msg`Main only, no specials` },
  { value: 'None', label: msg`None` },
] as const

// Short names for the segmented controls, where the full labels don't fit four across.
export const MONITOR_SHORT: Record<string, MessageDescriptor> = {
  All: msg({ message: 'All', context: 'monitor mode' }),
  Smart: msg`Smart`,
  MainOnly: msg({ message: 'Main only', comment: 'Monitor mode that skips specials' }),
  None: msg`None`,
}

export const MONITOR_HELP: Record<string, MessageDescriptor> = {
  All: msg`Every chapter released from now on is wanted.`,
  Smart: msg`Chapters released from now on are wanted and queued a batch at a time, ahead of where you're reading.`,
  MainOnly: msg`Chapters released from now on are wanted, except specials.`,
  None: msg`Chapters released from now on aren't wanted.`,
}

export const INCOGNITO_HELP: Record<string, MessageDescriptor> = {
  Off: msg`Reading counts in your stats and goes to your trackers.`,
  ScrobbleOnly: msg`Reading counts in your stats but isn't sent to your trackers.`,
  Full: msg`Kept out of your trackers, Rewind, stats and reading history.`,
}
