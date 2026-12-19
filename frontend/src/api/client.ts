import { i18n } from '@lingui/core'
import { t } from '@lingui/core/macro'
import { OFFLINE_CODE, OFFLINE_HEADER, QUEUED_HEADER } from '../pwa/contract'
import { isUnreachable } from '../sw/net'
import { getConnectivity, onConnectivityChange, setConnectivity } from '../lib/connectivity'

export interface InitializeInfo {
  apiRoot: string
  setupNeeded: boolean
  signInCovers: boolean
  oidc: { enabled: boolean; displayName: string; localLoginRestricted: boolean }
}

let initialize: Promise<InitializeInfo> | null = null
let knownApiRoot: string | null = null
let knownInitialize: InitializeInfo | null = null

export interface MakiPreloadBag {
  init?: Promise<Response> | null
  bootstrap?: Promise<Response> | null
  home?: Promise<Response> | null
  library?: Promise<Response> | null
  discover?: Promise<Response> | null
  series?: { id: number; promise: Promise<Response> } | null
  reader?: { id: number; promise: Promise<Response | null> } | null
}

export function takePreload<K extends keyof MakiPreloadBag>(key: K): MakiPreloadBag[K] | null {
  if (typeof window === 'undefined') return null
  const bag = (window as Window & { __makiPreload?: MakiPreloadBag }).__makiPreload
  if (!bag || !bag[key]) return null
  const value = bag[key]
  bag[key] = null
  return value
}

export const apiRootNow = (): string | null => knownApiRoot
export const initializeNow = (): InitializeInfo | null => knownInitialize

export function getInitialize(): Promise<InitializeInfo> {
  if (initialize) return initialize
  const preloaded = takePreload('init')
  const pending = (async () => {
    const res = preloaded ? await preloaded : await fetch('/initialize.json', { cache: 'no-cache' })
    if (!res.ok) throw new Error(t`Failed to initialize`)
    const info = (await res.json()) as InitializeInfo
    knownApiRoot = info.apiRoot
    knownInitialize = info
    return info
  })()
  initialize = pending
  pending.catch(() => {
    if (initialize === pending) initialize = null
  })
  return pending
}

export function invalidateInitialize(): void {
  initialize = null
  knownInitialize = null
}

export class UnauthorizedError extends Error {
  constructor(message?: string) {
    super(message ?? t`Unauthorized`)
    this.name = 'UnauthorizedError'
  }
}

export class ApiError extends Error {
  readonly status: number
  readonly code: string | null
  readonly permanentDeleteAvailable: boolean
  readonly seriesId: number | null
  readonly payload: unknown

  constructor(
    status: number,
    message: string,
    code: string | null = null,
    permanentDeleteAvailable = false,
    seriesId: number | null = null,
    payload: unknown = null,
  ) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.code = code
    this.permanentDeleteAvailable = permanentDeleteAvailable
    this.seriesId = seriesId
    this.payload = payload
  }
}

type UnauthorizedHandler = () => void
let onUnauthorized: UnauthorizedHandler | null = null
let sessionGeneration = 0

export function setUnauthorizedHandler(handler: UnauthorizedHandler | null): void {
  onUnauthorized = handler
}

export function beginSession(): void {
  sessionGeneration++
}

export const currentSession = (): number => sessionGeneration

function readCookie(name: string): string | null {
  const prefix = `${name}=`
  for (const part of document.cookie.split('; ')) {
    if (part.startsWith(prefix)) return decodeURIComponent(part.slice(prefix.length))
  }
  return null
}

const languageHeader = (): Record<string, string> => (i18n.locale ? { 'X-Maki-Language': i18n.locale } : {})

/** Antiforgery header alone (no Content-Type), for multipart uploads. */
export function xsrfHeader(): Record<string, string> {
  const token = readCookie('XSRF-TOKEN')
  return token ? { 'X-XSRF-TOKEN': token } : {}
}

export function authHeaders(extra?: HeadersInit, method?: string): HeadersInit {
  const safe = method === 'GET' || method === 'HEAD'
  return {
    ...(safe ? {} : { 'Content-Type': 'application/json' }),
    ...languageHeader(),
    ...(safe ? {} : xsrfHeader()),
    ...(extra as Record<string, string> | undefined),
  }
}

async function fetchApi(path: string, options: RequestInit = {}): Promise<{ res: Response; generation: number }> {
  const generation = sessionGeneration
  const init = await getInitialize()
  const method = (options.method ?? 'GET').toUpperCase()
  const res = await trackedFetch(`${init.apiRoot}${path}`, {
    ...options,
    credentials: 'same-origin',
    headers: authHeaders(options.headers, method),
  })
  return { res, generation }
}

export async function api<T>(path: string, options: RequestInit = {}): Promise<T> {
  return (await apiWithOrigin<T>(path, options)).data
}

const withJsonBody = (method: string, body?: unknown, init?: RequestInit): RequestInit => ({
  ...init,
  method,
  ...(body === undefined ? {} : { body: JSON.stringify(body) }),
})

export const apiPost = <T = void>(path: string, body?: unknown, init?: RequestInit) =>
  api<T>(path, withJsonBody('POST', body, init))

export const apiPut = <T = void>(path: string, body?: unknown, init?: RequestInit) =>
  api<T>(path, withJsonBody('PUT', body, init))

export const apiPatch = <T = void>(path: string, body?: unknown, init?: RequestInit) =>
  api<T>(path, withJsonBody('PATCH', body, init))

export const apiDelete = <T = void>(path: string, body?: unknown, init?: RequestInit) =>
  api<T>(path, withJsonBody('DELETE', body, init))

export function qs(params: Record<string, string | number | boolean | null | undefined>): string {
  const sp = new URLSearchParams()
  for (const [k, v] of Object.entries(params)) {
    if (v != null && v !== '') sp.set(k, String(v))
  }
  const s = sp.toString()
  return s ? `?${s}` : ''
}

export async function apiWithOrigin<T>(
  path: string,
  options: RequestInit = {},
): Promise<{ data: T; servedOffline: boolean }> {
  const { res, generation } = await fetchApi(path, options)
  return { data: await readResponse<T>(res, generation), servedOffline: servedOffline(res) }
}

export async function apiBlob(
  path: string,
  options: RequestInit = {},
): Promise<{ blob: Blob; headers: Headers }> {
  const { res, generation } = await fetchApi(path, options)
  if (!res.ok) await readResponse<never>(res, generation)
  return { blob: await res.blob(), headers: res.headers }
}

export const servedOffline = (res: Response): boolean =>
  res.headers.has(OFFLINE_HEADER) || res.headers.has(QUEUED_HEADER)

export async function trackedFetch(input: string, init: RequestInit): Promise<Response> {
  let res: Response
  try {
    res = await fetch(input, init)
  } catch (err) {
    const aborted = init.signal?.aborted || (err instanceof Error && err.name === 'AbortError')
    if (!aborted) setConnectivity('offline')
    throw err
  }
  setConnectivity(servedOffline(res) || isUnreachable(res) ? 'offline' : 'online')
  return res
}

let probeTimer: ReturnType<typeof setInterval> | undefined

function probeServer(): void {
  if (getConnectivity() !== 'offline') return
  void getInitialize()
    .then((init) => trackedFetch(`${init.apiRoot}/auth/me`, { credentials: 'same-origin', headers: authHeaders() }))
    .then((res) => res.body?.cancel())
    .catch(() => {})
}

function watchConnectivity(): void {
  if (getConnectivity() === 'offline') {
    probeTimer ??= setInterval(probeServer, 15_000)
  } else {
    clearInterval(probeTimer)
    probeTimer = undefined
  }
}

if (typeof window !== 'undefined') {
  onConnectivityChange(watchConnectivity)
  watchConnectivity()
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') probeServer()
  })
}

export const isOfflineUnavailable = (error: unknown): boolean =>
  error instanceof ApiError && error.code === OFFLINE_CODE

export function isServerUnreachable(error: unknown): boolean {
  if (error == null || error instanceof UnauthorizedError) return false
  if (error instanceof ApiError) return error.status === 502 || error.status === 503 || error.status === 504
  return true
}

export async function apiUpload<T>(path: string, form: FormData): Promise<T> {
  const generation = sessionGeneration
  const init = await getInitialize()
  const res = await trackedFetch(`${init.apiRoot}${path}`, {
    method: 'POST',
    credentials: 'same-origin',
    headers: { ...languageHeader(), ...xsrfHeader() },
    body: form,
  })
  return readResponse<T>(res, generation)
}

function tryParseJson(body: string): unknown {
  if (!body) return null
  try {
    return JSON.parse(body) as unknown
  } catch {
    return null
  }
}

async function readResponse<T>(res: Response, generation: number): Promise<T> {
  if (res.status === 401) {
    const json = tryParseJson(await res.text()) as { error?: string } | null
    if (generation === sessionGeneration) onUnauthorized?.()
    throw new UnauthorizedError(json?.error)
  }
  const body = await res.text()
  if (!res.ok) {
    const status = res.status
    const payload = tryParseJson(body)
    const obj = (payload && typeof payload === 'object' ? payload : null) as {
      error?: string
      message?: string
      detail?: string
      title?: string
      code?: string
      permanentDeleteAvailable?: boolean
      seriesId?: unknown
    } | null
    const code = obj?.code ?? null
    if (code === OFFLINE_CODE) throw new ApiError(status, t`Not available offline`, code)
    throw new ApiError(
      status,
      obj?.error ?? obj?.message ?? obj?.detail ?? obj?.title ?? t`The server returned an error (${status}).`,
      code,
      obj?.permanentDeleteAvailable === true,
      typeof obj?.seriesId === 'number' ? obj.seriesId : null,
      payload,
    )
  }
  if (!body) return undefined as T
  try {
    return JSON.parse(body) as T
  } catch {
    const status = res.status
    throw new ApiError(status, t`The server sent a response Maki could not read (${status}).`)
  }
}

export const archivedExistsSeriesId = (error: unknown): number | null =>
  error instanceof ApiError && error.code === 'error.series.archivedExists' ? error.seriesId : null
