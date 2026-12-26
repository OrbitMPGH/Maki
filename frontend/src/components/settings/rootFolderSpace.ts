import type { RootFolder } from '../../api/types'

export const GB = 1024 ** 3
const DEFAULT_MIN_FREE = 5 * GB

/** The free space downloads leave in the folder, in bytes. 0 never waits. */
export const keptFree = (folder: RootFolder) => folder.minFreeBytes ?? folder.defaultMinFreeBytes ?? DEFAULT_MIN_FREE

/** Downloads into it wait for room. */
export const isLow = (folder: RootFolder) => folder.freeSpace !== null && folder.freeSpace < keptFree(folder)
