import { useState } from 'react'

/**
 * The last value that was not null, so a dialog whose subject is cleared on close keeps showing it
 * through its exit transition instead of emptying while it fades.
 */
export function useKeptValue<T>(value: T | null): T | null {
  const [kept, setKept] = useState(value)
  if (value !== null && value !== kept) setKept(value)
  return value ?? kept
}
