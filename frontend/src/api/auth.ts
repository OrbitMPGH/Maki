import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { stopConnection } from './signalr'
import { api, ApiError, beginSession, currentSession, invalidateInitialize } from './client'
import { noteSignedInUser, noteSignedOut } from '../lib/pageState'
import { useSaveSettingsRecord } from './settingsRecord'
import { postToWorker } from '../lib/pwa/serviceWorker'
import { dropPushSubscription, repostPushSubscription } from './push'

type SetupDoneHandler = () => void
let onSetupDone: SetupDoneHandler | null = null

/**
 * Registered once by AuthProvider, which owns `setupNeeded` state. `POST auth/setup` succeeding is
 * the only place that state needs to flip without a page reload.
 */
export function setSetupDoneHandler(handler: SetupDoneHandler | null): void {
  onSetupDone = handler
}

function setSetupDone(): void {
  onSetupDone?.()
}

/**
 * The permission names the server sends in `MeDto.permissionNames`. Admin is expanded server-side, so
 * an admin's list already contains every other name and the client never has to know that Admin
 * implies the rest.
 */
export type Permission =
  | 'Admin'
  | 'AddSeries'
  | 'DeleteSeries'
  | 'DownloadChapters'
  | 'ManageDownloadQueue'
  | 'ManageSources'
  | 'EditMetadata'
  | 'ManageTags'
  | 'ChangeContentRating'
  | 'UseTrackers'
  | 'UseOpds'
  | 'ImportLibrary'
  | 'ArchiveSeries'

export interface Me {
  id: number
  userName: string
  displayName: string | null
  /** The flags enum as the server serialises it, e.g. "AddSeries, UseOpds"; read `permissionNames` instead. */
  permissions: string
  permissionNames: Permission[]
  isAdmin: boolean
  maxContentRating: string
  allRootFolders: boolean
  rootFolderIds: number[]
  twoFactorEnabled: boolean
  oidcLinked: boolean
  oidcUserName: string | null
  /** Effective single-user mode: the setting is on and only one account is enabled. */
  singleUser: boolean
  /** An admin made login names visible to everyone wherever no display name is set. */
  loginNamesVisible: boolean
}

export interface UserSummary extends Omit<Me, 'oidcUserName' | 'singleUser' | 'loginNamesVisible'> {
  disabled: boolean
  pendingSetup: boolean
  createdAt: string
  lastLoginAt: string | null
}

export interface LoginResult {
  requiresTwoFactor?: boolean
}

export type ApiKeyScope = 'Full' | 'Opds'

export interface ApiKey {
  id: number
  name: string
  prefix: string
  scope: ApiKeyScope
  createdAt: string
  lastUsedAt: string | null
  revokedAt: string | null
}

export interface CreatedApiKey {
  key: ApiKey
  /** Shown once. Only the digest is stored, so there is no way to retrieve it later. */
  secret: string
}

export interface AuthEvent {
  timestamp: string
  type: string
  userId: number | null
  userName: string
  clientIp: string | null
  userAgent: string | null
  detail: string | null
}

export const ME_QUERY_KEY = ['auth', 'me'] as const

/**
 * Drops every cached query except the identity one, so nothing one account fetched is shown to the
 * next. Runs on logout, on any 401 and on every sign-in.
 * The tab's own memory (filters, scroll, back links) is handled separately, by who signed in.
 *
 * Not qc.clear(): that tears down every Query instance, including the one the mounted useMe
 * observer is attached to, so a setQueryData right after builds a fresh instance the observer was
 * never subscribed to. Data updates in the cache, but nothing re-renders and AuthGate never swaps
 * screens. Keeping ME_QUERY_KEY's instance alive lets the caller's setQueryData notify it directly.
 */
export function dropAccountData(qc: QueryClient): void {
  // Every caller is a session boundary, so a late 401 from a request the old session sent is ignored.
  beginSession()
  // The live socket is account data too: it is in the old account's hub groups and would keep
  // delivering that account's inbox and admin events to whoever signs in next on this tab.
  stopConnection()
  // The sign-in page reads SSO state from the bootstrap payload, which an admin may have changed
  // since this tab loaded it.
  invalidateInitialize()
  void qc.cancelQueries({ queryKey: ME_QUERY_KEY })
  qc.removeQueries({
    predicate: (query) =>
      query.queryKey.length !== ME_QUERY_KEY.length ||
      !ME_QUERY_KEY.every((k, i) => query.queryKey[i] === k),
  })
}

// The server stores this as the user's zone when none is set yet, so streaks use local days
// before anybody opens Progress settings.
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
    // Noted before the data reaches any page, so a different user's first render never reads the
    // previous one's remembered filters.
    queryFn: async () => {
      const session = currentSession()
      const me = await api<Me>('/auth/me', { headers: browserTimeZoneHeader() })
      if (session === currentSession()) noteSignedInUser(me.id)
      return me
    },
    enabled,
    // A 401 here is the normal signed-out state, not a transient failure, so retrying it just delays
    // the login screen.
    retry: false,
    staleTime: 30_000,
  })
}

/**
 * `beforeEnter` runs once the session exists but before the cached identity flips and the app
 * replaces the form, so the sign-in page can show a moment of success first.
 */
export function useLogin(beforeEnter?: () => Promise<void>) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { username: string; password: string }) =>
      api<Me & LoginResult>('/auth/login', { method: 'POST', body: JSON.stringify(body) }),
    // The form shows the failure inline.
    meta: { silent: true },
    onMutate: () => ({ session: currentSession() }),
    onSuccess: async (result, _vars, context) => {
      // Two-factor is still pending, so there is no session yet and nothing to cache.
      if (result.requiresTwoFactor) return
      if (context?.session !== currentSession()) return
      await beforeEnter?.()
      if (context?.session !== currentSession()) return
      noteSignedInUser(result.id)
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, result)
    },
  })
}

export function useVerifyTwoFactor(beforeEnter?: () => Promise<void>) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { code: string; rememberMachine: boolean }) =>
      api<Me>('/auth/2fa', { method: 'POST', body: JSON.stringify(body) }),
    // The form shows the failure inline.
    meta: { silent: true },
    onMutate: () => ({ session: currentSession() }),
    onSuccess: async (me, _vars, context) => {
      if (context?.session !== currentSession()) return
      await beforeEnter?.()
      if (context?.session !== currentSession()) return
      noteSignedInUser(me.id)
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, me)
    },
  })
}

export function useSetup() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { username: string; password: string; displayName?: string }) =>
      api<Me>('/auth/setup', { method: 'POST', body: JSON.stringify(body) }),
    // The form shows the failure inline.
    meta: { silent: true },
    onMutate: () => ({ session: currentSession() }),
    onSuccess: (me, _vars, context) => {
      if (context?.session !== currentSession()) return
      noteSignedInUser(me.id)
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, me)
      setSetupDone()
    },
  })
}

export function useLogout() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      await dropPushSubscription()
      return api<void>('/auth/logout', { method: 'POST' })
    },
    onMutate: () => ({ session: currentSession() }),
    onSuccess: (_data, _vars, context) => {
      if (context?.session !== currentSession()) return
      // Browsing caches go with an explicit sign-out; saved chapters and queued progress stay,
      // keyed by user, for when the same person signs back in.
      const userId = qc.getQueryData<Me | null>(ME_QUERY_KEY)?.id
      if (userId !== undefined) void postToWorker({ type: 'purge-browse', userId })
      noteSignedOut()
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, null)
    },
  })
}

export function useChangePassword() {
  return useMutation({
    mutationFn: (body: { currentPassword: string; newPassword: string }) =>
      api<void>('/account/password', { method: 'POST', body: JSON.stringify(body) }),
    onSuccess: () => void repostPushSubscription(),
  })
}

export function useTwoFactorStatus() {
  return useQuery({
    queryKey: ['account', '2fa'],
    queryFn: () =>
      api<{
        enabled: boolean
        hasAuthenticator: boolean
        recoveryCodesLeft: number
        available: boolean
        hasPassword: boolean
        ssoDelegated: boolean
      }>('/account/2fa'),
  })
}

export function useStartTwoFactorSetup() {
  return useMutation({
    mutationFn: () =>
      api<{ sharedKey: string; authenticatorUri: string }>('/account/2fa/setup', { method: 'POST' }),
    onSuccess: () => void repostPushSubscription(),
  })
}

export function useEnableTwoFactor() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { code: string; password: string }) =>
      api<{ recoveryCodes: string[] }>('/account/2fa/enable', {
        method: 'POST',
        body: JSON.stringify(body),
      }),
    onSuccess: () => {
      void repostPushSubscription()
      void qc.invalidateQueries({ queryKey: ['account', '2fa'] })
      void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
    },
  })
}

export function useRegenerateRecoveryCodes() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { code: string; password: string }) =>
      api<{ recoveryCodes: string[] }>('/account/2fa/recovery-codes', {
        method: 'POST',
        body: JSON.stringify(body),
      }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['account', '2fa'] }),
  })
}

export function useDisableTwoFactor() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (password: string) =>
      api<void>('/account/2fa/disable', { method: 'POST', body: JSON.stringify({ password }) }),
    onSuccess: () => {
      void repostPushSubscription()
      void qc.invalidateQueries({ queryKey: ['account', '2fa'] })
      void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
    },
  })
}

export function useApiKeys() {
  return useQuery({
    queryKey: ['account', 'apikeys'],
    queryFn: () => api<ApiKey[]>('/account/apikeys'),
  })
}

export interface MintProof {
  /** `Password` when the account can sign in with one, otherwise a sign-in in the last ten minutes. */
  proof: 'Password' | 'RecentSignIn'
  recentSignInSecondsLeft: number
  canSignInAgain: boolean
}

export const MINT_PROOF_QUERY_KEY = ['account', 'mint-proof'] as const

/** What creating an API key or OPDS token will ask for. */
export function useMintProof(enabled = true) {
  return useQuery({
    queryKey: MINT_PROOF_QUERY_KEY,
    queryFn: () => api<MintProof>('/account/mint-proof'),
    enabled,
  })
}

/** A refused mint because the sign-in went stale: refetch so the form shows why. */
export function refreshMintProofOn(qc: QueryClient, error: unknown) {
  if (error instanceof ApiError && error.code === 'error.account.recentSignInRequired') {
    void qc.invalidateQueries({ queryKey: MINT_PROOF_QUERY_KEY })
  }
}

export function useCreateApiKey() {
  const qc = useQueryClient()
  return useMutation({
    // Full keys only: the OPDS feed token is minted and rotated on the OPDS settings card.
    mutationFn: (body: { name: string; password: string }) =>
      api<CreatedApiKey>('/account/apikeys', {
        method: 'POST',
        body: JSON.stringify({ ...body, scope: 'Full' }),
      }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['account', 'apikeys'] }),
    onError: (error) => refreshMintProofOn(qc, error),
  })
}

export function useRevokeApiKey() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/account/apikeys/${id}`, { method: 'DELETE' }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['account', 'apikeys'] }),
  })
}

/**
 * Confirms the password before linking single sign-on. The link itself is a browser navigation
 * that cannot carry one, so the server answers with a short-lived cookie the link then requires.
 */
export function useConfirmOidcLink() {
  return useMutation({
    mutationFn: (password: string) =>
      api<void>('/auth/oidc/link', { method: 'POST', body: JSON.stringify({ password }) }),
  })
}

export function useUnlinkOidc() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api<void>('/account/oidc', { method: 'DELETE' }),
    onSuccess: () => {
      void repostPushSubscription()
      void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
    },
  })
}

export function useRevokeSessions() {
  return useMutation({
    mutationFn: () => api<void>('/account/sessions/revoke-all', { method: 'POST' }),
    onSuccess: () => void repostPushSubscription(),
  })
}

/**
 * Which account Kavita's reading is attributed to. Instance-wide by necessity, since Kavita is one server
 * behind one API key, so everything it reports is one person's reading and there is no way to tell
 * two Kavita users apart from this side.
 */
export function useKavitaUser() {
  return useQuery({
    queryKey: ['settings', 'kavita', 'user'],
    queryFn: () => api<{ userId: number | null }>('/settings/kavita'),
  })
}

export function useSetKavitaUser() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (userId: number | null) =>
      api<{ userId: number | null }>('/settings/kavita/user', {
        method: 'PUT',
        body: JSON.stringify({ userId }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'kavita', 'user'] })
      void queryClient.invalidateQueries({ queryKey: ['settings', 'reader'] })
    },
  })
}

/**
 * The account list. Admin-only server-side, so `enabled` exists for the callers that render for
 * everybody and only need it when the viewer is an admin, without it a normal user fires a request
 * that can only ever 403.
 */
export function useUsers(enabled = true) {
  return useQuery({
    queryKey: ['users'],
    queryFn: () => api<UserSummary[]>('/users'),
    enabled,
  })
}

export interface SaveUserBody {
  username?: string
  password?: string
  displayName?: string
  permissions?: number
  maxContentRating?: string
  allRootFolders?: boolean
  rootFolderIds?: number[]
  disabled?: boolean
}

export interface UserMode {
  singleUser: boolean
  /** False while more than one account is enabled, when the mode cannot be switched on. */
  available: boolean
}

const USER_MODE_KEY = ['settings', 'usermode'] as const

export function useUserMode() {
  return useQuery({
    queryKey: USER_MODE_KEY,
    queryFn: () => api<UserMode>('/settings/usermode'),
  })
}

export function useSetUserMode() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (singleUser: boolean) =>
      api<UserMode>('/settings/usermode', { method: 'PUT', body: JSON.stringify({ singleUser }) }),
    onSuccess: (mode) => {
      qc.setQueryData(USER_MODE_KEY, mode)
      void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
    },
  })
}

const LOGIN_NAMES_KEY = ['settings', 'loginnames'] as const

export function useLoginNames() {
  return useQuery({
    queryKey: LOGIN_NAMES_KEY,
    queryFn: () => api<{ visible: boolean }>('/settings/loginnames'),
  })
}

export function useSetLoginNames() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (visible: boolean) =>
      api<{ visible: boolean }>('/settings/loginnames', { method: 'PUT', body: JSON.stringify({ visible }) }),
    onSuccess: (setting) => {
      qc.setQueryData(LOGIN_NAMES_KEY, setting)
      void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
      void qc.invalidateQueries({ queryKey: ['notes'] })
    },
  })
}

/** Adding, disabling or removing an account can end or start single-user mode. */
function invalidateAccountCount(qc: QueryClient) {
  void qc.invalidateQueries({ queryKey: ['users'] })
  void qc.invalidateQueries({ queryKey: USER_MODE_KEY })
  void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
}

export function useCreateUser() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: SaveUserBody) =>
      api<UserSummary>('/users', { method: 'POST', body: JSON.stringify(body) }),
    onSuccess: () => invalidateAccountCount(qc),
  })
}

export function useUpdateUser() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ...body }: SaveUserBody & { id: number }) =>
      api<UserSummary>(`/users/${id}`, { method: 'PUT', body: JSON.stringify(body) }),
    onSuccess: (_, { id }) => {
      // Also covers the edited account being the caller's own, whose permissions drive the whole nav.
      invalidateAccountCount(qc)
      if (qc.getQueryData<Me | null>(ME_QUERY_KEY)?.id === id) void repostPushSubscription()
    },
  })
}

export function useDeleteUser() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/users/${id}`, { method: 'DELETE' }),
    onSuccess: () => invalidateAccountCount(qc),
  })
}

export function useResetUserTwoFactor() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/users/${id}/2fa/reset`, { method: 'POST' }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

export function useUnlinkUserOidc() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/users/${id}/oidc`, { method: 'DELETE' }),
    onSuccess: (_, id) => {
      void qc.invalidateQueries({ queryKey: ['users'] })
      if (qc.getQueryData<Me | null>(ME_QUERY_KEY)?.id === id) {
        void repostPushSubscription()
        void qc.invalidateQueries({ queryKey: ME_QUERY_KEY })
      }
    },
  })
}

export function useAuditLog(limit = 200) {
  return useQuery({
    queryKey: ['users', 'auditlog', limit],
    queryFn: () => api<AuthEvent[]>(`/users/auditlog?limit=${limit}`),
  })
}

export interface SecuritySettings {
  requireHttps: boolean
  trustedProxies: string
  lockoutMaxAttempts: number
  lockoutMinutes: number
  sessionDays: number
}

export function useSecuritySettings() {
  return useQuery({
    queryKey: ['settings', 'security'],
    queryFn: () => api<SecuritySettings>('/settings/security'),
  })
}

export function useSaveSecuritySettings() {
  return useSaveSettingsRecord<SecuritySettings>(['settings', 'security'], '/settings/security')
}

export interface SignInPageSettings {
  /** A blurred mosaic of Safe-rated covers behind the sign-in card, seen by anyone who can reach it. */
  coverMosaic: boolean
}

export function useSignInPageSettings() {
  return useQuery({
    queryKey: ['settings', 'signin'],
    queryFn: () => api<SignInPageSettings>('/settings/signin'),
  })
}

export function useSaveSignInPageSettings() {
  return useSaveSettingsRecord<SignInPageSettings>(['settings', 'signin'], '/settings/signin')
}

export interface OidcSettings {
  enabled: boolean
  authority: string
  clientId: string
  clientSecret: string
  scopes: string
  displayName: string
  oidcOnly: boolean
  autoProvision: boolean
  usernameClaim: string
  adminClaim: string
  permissionClaim: string
  /** Read-only: the redirect URI to register with the provider. */
  redirectPath: string
  /** Read-only: MAKI_ALLOW_LOCAL_LOGIN is set, so `oidcOnly` is currently being ignored. */
  breakGlassActive: boolean
}

export function useOidcSettings() {
  return useQuery({
    queryKey: ['settings', 'oidc'],
    queryFn: () => api<OidcSettings>('/settings/oidc'),
  })
}

export function useSaveOidcSettings() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: OidcSettings) =>
      api<OidcSettings>('/settings/oidc', { method: 'PUT', body: JSON.stringify(body) }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['settings', 'oidc'] }),
  })
}
