import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { stopConnection } from './signalr'
import { api, apiDelete, apiPost, apiPut, ApiError, beginSession, currentSession, invalidateInitialize } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import { noteSignedInUser, noteSignedOut } from '../lib/pageState'
import { useSaveSettingsRecord } from './settingsRecord'
import { postToWorker } from '../lib/pwa/serviceWorker'
import { dropPushSubscription, repostPushSubscription } from './push'

type SetupDoneHandler = () => void
let onSetupDone: SetupDoneHandler | null = null

export function setSetupDoneHandler(handler: SetupDoneHandler | null): void {
  onSetupDone = handler
}

export type Permission =
  | 'Admin' | 'AddSeries' | 'DeleteSeries' | 'DownloadChapters' | 'ManageDownloadQueue'
  | 'ManageSources' | 'EditMetadata' | 'ManageTags' | 'ChangeContentRating'
  | 'UseTrackers' | 'UseOpds' | 'ImportLibrary' | 'ArchiveSeries'

export interface Me {
  id: number; userName: string; displayName: string | null
  permissions: string; permissionNames: Permission[]; isAdmin: boolean
  maxContentRating: string; allRootFolders: boolean; rootFolderIds: number[]
  twoFactorEnabled: boolean; oidcLinked: boolean; oidcUserName: string | null
  singleUser: boolean; loginNamesVisible: boolean
}

export interface UserSummary extends Omit<Me, 'oidcUserName' | 'singleUser' | 'loginNamesVisible'> {
  disabled: boolean; pendingSetup: boolean; createdAt: string; lastLoginAt: string | null
}

export interface LoginResult { requiresTwoFactor?: boolean }
export type ApiKeyScope = 'Full' | 'Opds'

export interface ApiKey {
  id: number; name: string; prefix: string; scope: ApiKeyScope
  createdAt: string; lastUsedAt: string | null; revokedAt: string | null
}

export interface CreatedApiKey { key: ApiKey; secret: string }

export interface AuthEvent {
  timestamp: string; type: string; userId: number | null; userName: string
  clientIp: string | null; userAgent: string | null; detail: string | null
}

export const ME_QUERY_KEY = ['auth', 'me'] as const
export const MINT_PROOF_QUERY_KEY = ['account', 'mint-proof'] as const
const TWO_FA_KEY = ['account', '2fa'] as const
const API_KEYS_KEY = ['account', 'apikeys'] as const
const USER_MODE_KEY = ['settings', 'usermode'] as const
const LOGIN_NAMES_KEY = ['settings', 'loginnames'] as const
const ACCOUNT_COUNT_KEYS = [['users'], USER_MODE_KEY, ME_QUERY_KEY] as const

/**
 * Drops every cached query except ME_QUERY_KEY so nothing leaks across accounts.
 * Not qc.clear(): that tears down mounted useMe observers so a subsequent setQueryData would not re-render AuthGate.
 */
export function dropAccountData(qc: QueryClient): void {
  beginSession()
  stopConnection()
  invalidateInitialize()
  void qc.cancelQueries({ queryKey: ME_QUERY_KEY })
  qc.removeQueries({
    predicate: (q) => q.queryKey.length !== ME_QUERY_KEY.length || !ME_QUERY_KEY.every((k, i) => q.queryKey[i] === k),
  })
}

function browserTimeZoneHeader(): Record<string, string> {
  try {
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone
    return zone ? { 'X-Maki-TimeZone': zone } : {}
  } catch {
    return {}
  }
}

export function useMe(enabled = true) {
  return useQuery({
    queryKey: ME_QUERY_KEY,
    queryFn: async () => {
      const session = currentSession()
      const me = await api<Me>('/auth/me', { headers: browserTimeZoneHeader() })
      if (session === currentSession()) noteSignedInUser(me.id)
      return me
    },
    enabled,
    retry: false,
    staleTime: 30_000,
  })
}

function useSignInMutation<TResult extends Me & LoginResult, TBody>(
  path: string,
  opts?: { beforeEnter?: () => Promise<void>; onComplete?: () => void },
) {
  const qc = useQueryClient()
  const finish = (result: TResult) => {
    noteSignedInUser(result.id)
    dropAccountData(qc)
    qc.setQueryData(ME_QUERY_KEY, result)
    opts?.onComplete?.()
  }
  return useMutation({
    mutationFn: (body: TBody) => apiPost<TResult>(path, body),
    meta: { silent: true },
    onMutate: () => ({ session: currentSession() }),
    onSuccess: (result, _vars, context) => {
      if (result.requiresTwoFactor || context?.session !== currentSession()) return
      if (!opts?.beforeEnter) return finish(result)
      return opts.beforeEnter().then(() => {
        if (context?.session === currentSession()) finish(result)
      })
    },
  })
}

export const useLogin = (beforeEnter?: () => Promise<void>) =>
  useSignInMutation<Me & LoginResult, { username: string; password: string }>('/auth/login', { beforeEnter })

export const useVerifyTwoFactor = (beforeEnter?: () => Promise<void>) =>
  useSignInMutation<Me, { code: string; rememberMachine: boolean }>('/auth/2fa', { beforeEnter })

export const useSetup = () =>
  useSignInMutation<Me, { username: string; password: string; displayName?: string }>('/auth/setup', {
    onComplete: () => onSetupDone?.(),
  })

export function useLogout() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      await dropPushSubscription()
      return apiPost<void>('/auth/logout')
    },
    onMutate: () => ({ session: currentSession() }),
    onSuccess: (_data, _vars, context) => {
      if (context?.session !== currentSession()) return
      const userId = qc.getQueryData<Me | null>(ME_QUERY_KEY)?.id
      if (userId !== undefined) void postToWorker({ type: 'purge-browse', userId })
      noteSignedOut()
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, null)
    },
  })
}

export const useChangePassword = () =>
  useApiMutation((body: { currentPassword: string; newPassword: string }) => apiPost('/account/password', body), {
    onSuccess: () => void repostPushSubscription(),
  })

export const useTwoFactorStatus = () =>
  useApiQuery<{
    enabled: boolean; hasAuthenticator: boolean; recoveryCodesLeft: number
    available: boolean; hasPassword: boolean; ssoDelegated: boolean
  }>(TWO_FA_KEY, '/account/2fa')

export const useStartTwoFactorSetup = () =>
  useApiMutation(() => apiPost<{ sharedKey: string; authenticatorUri: string }>('/account/2fa/setup'), {
    onSuccess: () => void repostPushSubscription(),
  })

export const useEnableTwoFactor = () =>
  useApiMutation(
    (body: { code: string; password: string }) => apiPost<{ recoveryCodes: string[] }>('/account/2fa/enable', body),
    { invalidate: [TWO_FA_KEY, ME_QUERY_KEY], onSuccess: () => void repostPushSubscription() },
  )

export const useRegenerateRecoveryCodes = () =>
  useApiMutation(
    (body: { code: string; password: string }) =>
      apiPost<{ recoveryCodes: string[] }>('/account/2fa/recovery-codes', body),
    { invalidate: [TWO_FA_KEY] },
  )

export const useDisableTwoFactor = () =>
  useApiMutation((password: string) => apiPost('/account/2fa/disable', { password }), {
    invalidate: [TWO_FA_KEY, ME_QUERY_KEY],
    onSuccess: () => void repostPushSubscription(),
  })

export const useApiKeys = () => useApiQuery<ApiKey[]>(API_KEYS_KEY, '/account/apikeys')

export interface MintProof {
  proof: 'Password' | 'RecentSignIn'
  recentSignInSecondsLeft: number
  canSignInAgain: boolean
}

export const useMintProof = (enabled = true) =>
  useApiQuery<MintProof>(MINT_PROOF_QUERY_KEY, '/account/mint-proof', { enabled })

export function refreshMintProofOn(qc: QueryClient, error: unknown) {
  if (error instanceof ApiError && error.code === 'error.account.recentSignInRequired') {
    void qc.invalidateQueries({ queryKey: MINT_PROOF_QUERY_KEY })
  }
}

export function useCreateApiKey() {
  const qc = useQueryClient()
  return useApiMutation(
    (body: { name: string; password: string }) => apiPost<CreatedApiKey>('/account/apikeys', { ...body, scope: 'Full' }),
    { invalidate: [API_KEYS_KEY], onError: (error) => refreshMintProofOn(qc, error) },
  )
}

export const useRevokeApiKey = () =>
  useApiMutation((id: number) => apiDelete(`/account/apikeys/${id}`), { invalidate: [API_KEYS_KEY] })

export const useConfirmOidcLink = () =>
  useApiMutation((password: string) => apiPost('/auth/oidc/link', { password }))

export const useUnlinkOidc = () =>
  useApiMutation(() => apiDelete('/account/oidc'), {
    invalidate: [ME_QUERY_KEY],
    onSuccess: () => void repostPushSubscription(),
  })

export const useRevokeSessions = () =>
  useApiMutation(() => apiPost('/account/sessions/revoke-all'), { onSuccess: () => void repostPushSubscription() })

export const useKavitaUser = () => useApiQuery<{ userId: number | null }>(['settings', 'kavita', 'user'], '/settings/kavita')

export const useSetKavitaUser = () =>
  useApiMutation((userId: number | null) => apiPut<{ userId: number | null }>('/settings/kavita/user', { userId }), {
    invalidate: [['settings', 'kavita', 'user'], ['settings', 'reader']],
  })

export const useUsers = (enabled = true) => useApiQuery<UserSummary[]>(['users'], '/users', { enabled })

export interface SaveUserBody {
  username?: string; password?: string; displayName?: string; permissions?: number
  maxContentRating?: string; allRootFolders?: boolean; rootFolderIds?: number[]; disabled?: boolean
}

export interface UserMode { singleUser: boolean; available: boolean }

export const useUserMode = () => useApiQuery<UserMode>(USER_MODE_KEY, '/settings/usermode')

export const useSetUserMode = () =>
  useApiMutation((singleUser: boolean) => apiPut<UserMode>('/settings/usermode', { singleUser }), {
    setQuery: USER_MODE_KEY,
    invalidate: [ME_QUERY_KEY],
  })

export const useLoginNames = () => useApiQuery<{ visible: boolean }>(LOGIN_NAMES_KEY, '/settings/loginnames')

export const useSetLoginNames = () =>
  useApiMutation((visible: boolean) => apiPut<{ visible: boolean }>('/settings/loginnames', { visible }), {
    setQuery: LOGIN_NAMES_KEY,
    invalidate: [ME_QUERY_KEY, ['notes']],
  })

export const useCreateUser = () =>
  useApiMutation((body: SaveUserBody) => apiPost<UserSummary>('/users', body), { invalidate: ACCOUNT_COUNT_KEYS })

export const useUpdateUser = () =>
  useApiMutation(({ id, ...body }: SaveUserBody & { id: number }) => apiPut<UserSummary>(`/users/${id}`, body), {
    invalidate: ACCOUNT_COUNT_KEYS,
    onSuccess: (_, { id }, qc) => {
      if (qc.getQueryData<Me | null>(ME_QUERY_KEY)?.id === id) void repostPushSubscription()
    },
  })

export const useDeleteUser = () =>
  useApiMutation((id: number) => apiDelete(`/users/${id}`), { invalidate: ACCOUNT_COUNT_KEYS })

export const useResetUserTwoFactor = () =>
  useApiMutation((id: number) => apiPost(`/users/${id}/2fa/reset`), { invalidate: [['users']] })

export const useUnlinkUserOidc = () =>
  useApiMutation((id: number) => apiDelete(`/users/${id}/oidc`), {
    invalidate: [['users']],
    onSuccess: (_, id, qc) => {
      if (qc.getQueryData<Me | null>(ME_QUERY_KEY)?.id === id) {
        void repostPushSubscription()
        void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
      }
    },
  })

export const useAuditLog = (limit = 200) =>
  useApiQuery<AuthEvent[]>(['users', 'auditlog', limit], `/users/auditlog?limit=${limit}`)

export interface SecuritySettings {
  requireHttps: boolean; trustedProxies: string; lockoutMaxAttempts: number; lockoutMinutes: number; sessionDays: number
}

export const useSecuritySettings = () => useApiQuery<SecuritySettings>(['settings', 'security'], '/settings/security')
export const useSaveSecuritySettings = () =>
  useSaveSettingsRecord<SecuritySettings>(['settings', 'security'], '/settings/security')

export interface SignInPageSettings { coverMosaic: boolean }

export const useSignInPageSettings = () => useApiQuery<SignInPageSettings>(['settings', 'signin'], '/settings/signin')
export const useSaveSignInPageSettings = () =>
  useSaveSettingsRecord<SignInPageSettings>(['settings', 'signin'], '/settings/signin')

export interface OidcSettings {
  enabled: boolean; authority: string; clientId: string; clientSecret: string; scopes: string
  displayName: string; oidcOnly: boolean; autoProvision: boolean; usernameClaim: string
  adminClaim: string; permissionClaim: string; redirectPath: string; breakGlassActive: boolean
}

export const useOidcSettings = () => useApiQuery<OidcSettings>(['settings', 'oidc'], '/settings/oidc')
export const useSaveOidcSettings = () =>
  useApiMutation((body: OidcSettings) => apiPut<OidcSettings>('/settings/oidc', body), {
    invalidate: [['settings', 'oidc']],
  })
