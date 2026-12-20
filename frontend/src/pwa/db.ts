import { openDB, type DBSchema, type IDBPDatabase } from 'idb'
import { randomUUID } from '../lib/uuid'
import {
  MAX_REPORT_SECONDS, type OfflineChapter, type ProgressRow, type ProgressRowState, type ProgressWrite, type QueuedProgress,
} from './contract'
interface PrefRecord { userId: number; name: string; value: unknown }
interface PwaSchema extends DBSchema {
  session: { key: string; value: { userId: number | null } }
  offlineChapters:  { key: [number, number]; value: OfflineChapter; indexes: { bySeries: [number, number] } }
  progressQueue:  { key: number; value: ProgressRow; indexes: { byChapter: [number, number] } }
  prefs: { key: [number, string]; value: PrefRecord }
}
const DB_NAME = 'maki-pwa'
const DB_VERSION = 1
const SESSION_KEY = 'current'
let opening: Promise<IDBPDatabase<PwaSchema>> | null = null

function db(): Promise<IDBPDatabase<PwaSchema>> {
  if (opening) return opening
  const pending = openDB<PwaSchema>(DB_NAME, DB_VERSION, {
    upgrade(database, oldVersion) {
      if (oldVersion < 1) {
        database.createObjectStore('session')
        database .createObjectStore('offlineChapters', { keyPath: ['userId', 'chapterId'] }) .createIndex('bySeries', ['userId', 'seriesId'])
        database .createObjectStore('progressQueue', { keyPath: 'id', autoIncrement: true }) .createIndex('byChapter', ['userId', 'chapterId'])
        database.createObjectStore('prefs', { keyPath: ['userId', 'name'] })
      }
    },
    blocking() {
      void pending.then((d) => d.close())
      if (opening === pending) opening = null
    },
    terminated() { if (opening === pending) opening = null },
  })
  opening = pending
  pending.catch(() => { if (opening === pending) opening = null })
  return pending
}

function userRange(userId: number): IDBKeyRange { return IDBKeyRange.bound([userId], [userId, []]) }

export async function readSessionUser(): Promise<number | null> { const row = await (await db()).get('session', SESSION_KEY); return row?.userId ?? null }

export async function writeSessionUser(userId: number | null): Promise<void> { await (await db()).put('session', { userId }, SESSION_KEY) }

function byId(a: QueuedProgress, b: QueuedProgress): number { return a.id - b.id }

function freshRows(write: ProgressWrite, seconds: number): ProgressRow[] {
  const rows: ProgressRow[] = []
  let left = Math.max(0, seconds)
  do { const take = Math.min(left, MAX_REPORT_SECONDS); left -= take; rows.push({ ...write, seconds: take, opId: randomUUID(), mergeable: left === 0, state: 'pending', attempts: 0 }) } while (left > 0)
  return rows
}

export async function insertCapturedProgress(write: ProgressWrite & { opId: string }): Promise<void> {
  await (await db()).add('progressQueue', { ...write, seconds: Math.max(0, write.seconds), mergeable: false, state: 'pending', attempts: 0 })
}

export async function mergeProgress(write: ProgressWrite): Promise<void> {
  const tx = (await db()).transaction('progressQueue', 'readwrite')
  const rows = (await tx.store .index('byChapter') .getAll(IDBKeyRange.only([write.userId, write.chapterId]))) as QueuedProgress[]
  const open = rows .filter((r) => r.mergeable && r.state === 'pending') .sort(byId) .at(-1)
  const seconds = Math.max(0, write.seconds)
  const writes: Promise<unknown>[] = []
  if (open && open.seconds + seconds <= MAX_REPORT_SECONDS) {
    writes.push(tx.store.put({
      ...open, seriesId: write.seriesId || open.seriesId, pageIndex: write.pageIndex, pageOffset: write.pageOffset,
      completed: open.completed || write.completed, held: write.held, seconds: open.seconds + seconds, clientTime: write.clientTime, opId: randomUUID(),
    }))
  } else {
    if (open) writes.push(tx.store.put({ ...open, mergeable: false }))
    for (const row of freshRows(write, seconds)) writes.push(tx.store.add(row))
  }
  await Promise.all([...writes, tx.done])
}

export async function listProgress(userId: number): Promise<QueuedProgress[]> {
  const rows = (await (await db()).getAllFromIndex('progressQueue', 'byChapter', userRange(userId))) as QueuedProgress[]
  return rows.sort(byId)
}

export async function progressForChapter(userId: number, chapterId: number): Promise<QueuedProgress[]> {
  const rows = (await (await db()).getAllFromIndex( 'progressQueue', 'byChapter', IDBKeyRange.only([userId, chapterId]))) as QueuedProgress[]
  return rows.sort(byId)
}

export async function setProgressState(id: number, state: ProgressRowState, attempts?: number): Promise<boolean> {
  const tx = (await db()).transaction('progressQueue', 'readwrite')
  const row = await tx.store.get(id)
  const mergeable = row ? row.mergeable && state !== 'sending' : false
  await Promise.all([row && tx.store.put({ ...row, state, mergeable, attempts: attempts ?? row.attempts }), tx.done])
  return row !== undefined
}

export async function deleteProgress(id: number): Promise<void> { await (await db()).delete('progressQueue', id) }

export async function resetSendingProgress(): Promise<void> {
  const tx = (await db()).transaction('progressQueue', 'readwrite')
  let cursor = await tx.store.openCursor()
  while (cursor) {
    if (cursor.value.state === 'sending') await cursor.update({ ...cursor.value, state: 'pending' })
    cursor = await cursor.continue()
  }
  await tx.done
}

export async function getOfflineChapter(userId: number, chapterId: number): Promise<OfflineChapter | undefined> { return (await db()).get('offlineChapters', [userId, chapterId]) }

export async function putOfflineChapter(record: OfflineChapter): Promise<void> { await (await db()).put('offlineChapters', record) }

export async function updateOfflineChapter(
  userId: number,
  chapterId: number,
  patch: Partial<Omit<OfflineChapter, 'userId' | 'chapterId'>>,
): Promise<OfflineChapter | undefined> {
  const tx = (await db()).transaction('offlineChapters', 'readwrite')
  const row = await tx.store.get([userId, chapterId])
  const next = row ? { ...row, ...patch } : undefined
  await Promise.all([next && tx.store.put(next), tx.done])
  return next
}

export async function deleteOfflineChapter(userId: number, chapterId: number): Promise<void> { await (await db()).delete('offlineChapters', [userId, chapterId]) }

export async function listOfflineChapters(userId: number): Promise<OfflineChapter[]> { return (await db()).getAll('offlineChapters', userRange(userId)) }

export async function listOfflineChaptersForSeries(userId: number, seriesId: number): Promise<OfflineChapter[]> {
  return (await db()).getAllFromIndex('offlineChapters', 'bySeries', IDBKeyRange.only([userId, seriesId]))
}

export async function getPref<T>(userId: number, name: string): Promise<T | undefined> {
  const row = await (await db()).get('prefs', [userId, name])
  return row?.value as T | undefined
}

export async function setPref(userId: number, name: string, value: unknown): Promise<void> { await (await db()).put('prefs', { userId, name, value }) }

export async function deletePref(userId: number, name: string): Promise<void> { await (await db()).delete('prefs', [userId, name]) }

export async function deleteUserRecords(userId: number): Promise<void> {
  const tx = (await db()).transaction(['offlineChapters', 'progressQueue', 'prefs'], 'readwrite')
  const range = userRange(userId)
  await tx.objectStore('offlineChapters').delete(range)
  await tx.objectStore('prefs').delete(range)
  let cursor = await tx.objectStore('progressQueue').index('byChapter').openCursor(range)
  while (cursor) { await cursor.delete(); cursor = await cursor.continue() }
  await tx.done
}
