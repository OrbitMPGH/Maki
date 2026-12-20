export interface StorageEstimate { usage: number; quota: number }

export async function estimate(): Promise<StorageEstimate | null> {
  try {
    if (typeof navigator.storage?.estimate !== 'function') return null
    const { usage, quota } = await navigator.storage.estimate()
    return { usage: usage ?? 0, quota: quota ?? 0 }
  } catch { return null }
}

export async function isPersisted(): Promise<boolean | null> {
  try {
    if (typeof navigator.storage?.persisted !== 'function') return null
    return await navigator.storage.persisted()
  } catch { return null }
}

export async function requestPersistence(): Promise<boolean> {
  try {
    if (typeof navigator.storage?.persist !== 'function') return false
    return await navigator.storage.persist()
  } catch { return false }
}
