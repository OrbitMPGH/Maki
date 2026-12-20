import { readSessionUser, writeSessionUser } from '../pwa/db'

let known: Promise<number | null> | null = null
let generation = 0

export function userGeneration(): number { return generation }

export function currentUser(): Promise<number | null> { known ??= readSessionUser().catch(() => null); return known }

export async function setUser(userId: number | null): Promise<void> {
  const previous = known
  known = Promise.resolve(userId)
  generation++
  if (previous && (await previous) === userId) return
  try { await writeSessionUser(userId) } catch {
  }
}
