import { useApiQuery, postHook, putHook, qHook } from './queryHelpers'
import type { TorrentProposalDto } from './upgrades'

export interface TorrentLifecycleSettings { stallHours: number; seedRatio: number | null; seedMinutes: number | null }
export interface SeedLimitImport { seedRatio: number | null; seedMinutes: number | null; found: boolean }
export const MAX_STALL_HOURS = 168
export const MAX_SEED_RATIO = 1000
export const MAX_SEED_MINUTES = 525_600
const LIFECYCLE_KEY = ['settings', 'downloadclient', 'lifecycle'] as const
export const useTorrentLifecycle = qHook<TorrentLifecycleSettings>(LIFECYCLE_KEY, '/settings/downloadclient/lifecycle')
export const useSaveTorrentLifecycle = putHook<TorrentLifecycleSettings, TorrentLifecycleSettings>('/settings/downloadclient/lifecycle', { setQuery: LIFECYCLE_KEY })
export const useImportSeedLimits = postHook<SeedLimitImport>('/settings/downloadclient/lifecycle/import', { invalidate: [LIFECYCLE_KEY] })
export const useDeclinedReleases = (enabled = true) => useApiQuery<TorrentProposalDto[]>(['upgrades', 'proposals', 'dismissed'], '/upgrades/proposals?status=dismissed', { enabled })
export const useUnblockRelease = postHook<void, number>((id) => `/upgrades/proposals/${id}/unblock`, { meta: { silent: true }, invalidate: [['upgrades', 'proposals']] })
