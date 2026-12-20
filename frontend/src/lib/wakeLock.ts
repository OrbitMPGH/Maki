export function wakeLockSupported(): boolean { return typeof navigator !== 'undefined' && 'wakeLock' in navigator }

export async function requestWakeLock(): Promise<WakeLockSentinel | null> {
  if (!wakeLockSupported()) return null
  try { return await navigator.wakeLock.request('screen') } catch { return null }
}
