import { http, HttpResponse } from 'msw'
import type { Me } from '../../src/api/auth'

/** Matches `apiRoot` in the real `/initialize.json`, so mocked paths read like the server's routes. */
export const API_ROOT = '/api/v1'

/** `/series/:id` → `/api/v1/series/:id`, for use as an MSW path. */
export const api = (path: string) => `${API_ROOT}${path}`

/**
 * The clock every story runs at (preview.tsx pins `Date` to it), so "3 days ago" and streaks never
 * drift between runs. Build fixture dates from these helpers rather than typing ISO strings.
 */
export const NOW = new Date('2026-10-19T12:00:00Z')
export const minutesAgo = (n: number) => new Date(NOW.getTime() - n * 60_000).toISOString()
export const hoursAgo = (n: number) => minutesAgo(n * 60)
export const daysAgo = (n: number) => hoursAgo(n * 24)
export const daysAhead = (n: number) => daysAgo(-n)

/** A generated cover served by the `/mock/cover/:seed` handler: a gradient with the title on it. */
export const cover = (seed: string | number) => `/mock/cover/${encodeURIComponent(String(seed))}.svg`
/** A generated manga page for the reader, served by `/mock/page/:seed/:n`. */
export const pageImage = (seed: string | number, n: number) => `/mock/page/${encodeURIComponent(String(seed))}/${n}.svg`
/** A generated two-page spread, twice a page's width, its halves marked in right-to-left reading order. */
export const spreadImage = (seed: string | number, n: number) => `/mock/spread/${encodeURIComponent(String(seed))}/${n}.svg`
/** A generated webtoon slice, three times taller than it is wide. */
export const stripImage = (seed: string | number, n: number) => `/mock/strip/${encodeURIComponent(String(seed))}/${n}.svg`
/** A generated wide banner/backdrop image. */
export const banner = (seed: string | number) => `/mock/banner/${encodeURIComponent(String(seed))}.svg`

const ALL_PERMISSIONS: Me['permissionNames'] = [
  'Admin',
  'AddSeries',
  'DeleteSeries',
  'DownloadChapters',
  'ManageDownloadQueue',
  'ManageSources',
  'EditMetadata',
  'ManageTags',
  'ChangeContentRating',
  'UseTrackers',
  'UseOpds',
  'ImportLibrary',
  'ArchiveSeries',
]

export const adminMe: Me = {
  id: 1,
  userName: 'maki',
  displayName: 'Maki',
  permissions: ALL_PERMISSIONS.join(', '),
  permissionNames: ALL_PERMISSIONS,
  isAdmin: true,
  maxContentRating: 'pornographic',
  allRootFolders: true,
  rootFolderIds: [],
  twoFactorEnabled: false,
  oidcLinked: false,
  oidcUserName: null,
  singleUser: false,
  loginNamesVisible: false,
}

/** A signed-in non-admin who reads and requests but cannot add, delete or download directly. */
export const readerMe: Me = {
  ...adminMe,
  id: 2,
  userName: 'reader',
  displayName: 'Rin',
  permissions: 'UseTrackers, UseOpds',
  permissionNames: ['UseTrackers', 'UseOpds'],
  isAdmin: false,
  maxContentRating: 'suggestive',
  allRootFolders: false,
  rootFolderIds: [1],
}

/** Story-level override for who is signed in. Prefer `parameters: { auth: 'reader' }`. */
export const signedInAs = (me: Me | null) =>
  http.get(api('/auth/me'), () =>
    me ? HttpResponse.json(me) : HttpResponse.json({ error: 'Not signed in' }, { status: 401 }),
  )

/** Answers an endpoint with the app's error body shape. */
export const failWith = (status: number, error = 'Something went wrong on the server', code = 'error.generic') =>
  HttpResponse.json({ code, error }, { status })

/** Never resolves, for loading/skeleton stories. */
export const neverResolve = () => new Promise<never>(() => {})

type JsonBody = Parameters<typeof HttpResponse.json>[0]
type HttpMethod = 'get' | 'post' | 'put' | 'patch' | 'delete'
const resolveBody = (body: JsonBody | (() => JsonBody)) => (typeof body === 'function' ? (body as () => JsonBody)() : body)

export const getJson = (path: string, body: JsonBody | (() => JsonBody), status?: number) =>
  http.get(api(path), () => HttpResponse.json(resolveBody(body), status ? { status } : undefined))

export const postJson = (path: string, body?: JsonBody | (() => JsonBody), status?: number) =>
  http.post(api(path), async ({ request }) =>
    HttpResponse.json(body === undefined ? ((await request.json().catch(() => ({}))) as JsonBody) : resolveBody(body), status ? { status } : undefined),
  )

export const putJson = (path: string, body?: JsonBody | (() => JsonBody), status?: number) =>
  http.put(api(path), async ({ request }) =>
    HttpResponse.json(body === undefined ? ((await request.json().catch(() => ({}))) as JsonBody) : resolveBody(body), status ? { status } : undefined),
  )

export const patchJson = (path: string, body?: JsonBody | (() => JsonBody), status?: number) =>
  http.patch(api(path), async ({ request }) =>
    HttpResponse.json(body === undefined ? ((await request.json().catch(() => ({}))) as JsonBody) : resolveBody(body), status ? { status } : undefined),
  )

export const delJson = (path: string, body?: JsonBody, status?: number) =>
  http.delete(api(path), () => (body === undefined ? new HttpResponse(null, { status: status ?? 204 }) : HttpResponse.json(body, status ? { status } : undefined)))

export const getHang = (path: string) => http.get(api(path), neverResolve)

export const getFail = (path: string, status = 500, error?: string, code?: string) =>
  http.get(api(path), () => failWith(status, error, code))

export const failApi = (method: HttpMethod, path: string, status = 500, error?: string, code?: string) =>
  http[method](api(path), () => failWith(status, error, code))

export const emptyApi = (method: HttpMethod, path: string, status = 204) =>
  http[method](api(path), () => new HttpResponse(null, { status }))

export const okRoutes = (method: HttpMethod, paths: string[], status = 204) => paths.map((p) => emptyApi(method, p, status))

export const getRoutes = (routes: Record<string, JsonBody | (() => JsonBody)>) => Object.entries(routes).map(([p, b]) => getJson(p, b))

export const getPutRoutes = (routes: Record<string, JsonBody | (() => JsonBody)>) =>
  Object.entries(routes).flatMap(([p, b]) => [getJson(p, b), putJson(p)])

export const spyJson = <T = unknown>(
  method: 'post' | 'put' | 'patch',
  path: string,
  spy: (body: T, params: Record<string, string | readonly string[] | undefined>) => void,
  res?: JsonBody | ((body: T) => JsonBody),
  status?: number,
) =>
  http[method](api(path), async ({ request, params }) => {
    const body = (await request.json()) as T
    spy(body, params)
    const out = res === undefined ? (body as JsonBody) : typeof res === 'function' ? (res as (b: T) => JsonBody)(body) : res
    return HttpResponse.json(out, status ? { status } : undefined)
  })
