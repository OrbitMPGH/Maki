import { vi } from 'vitest'

/** Settings records as the server keeps them, for a test: GET answers what is stored, PUT replaces it and is written down. */
export function settingsServer(records: Record<string, object>) {
  const stored = new Map(Object.entries(records))
  const sent: { path: string; body: unknown }[] = []
  /** Answers wait for this. */
  let gate: Promise<void> = Promise.resolve()
  let open = () => {}
  const answer = (body: unknown, status = 200) =>
    new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
  vi.stubGlobal('fetch', async (input: string, init: RequestInit = {}) => {
    const url = String(input)
    if (url.endsWith('/initialize.json')) {
      return answer({ apiRoot: '/api/v1', setupNeeded: false, signInCovers: false, oidc: { enabled: false, displayName: '', localLoginRestricted: false } })
    }
    await gate
    const path = url.replace(/^.*\/api\/v1/, '')
    if (init.method === 'PUT') {
      const body = JSON.parse(String(init.body)) as object
      sent.push({ path, body })
      stored.set(path, body)
      return answer(body)
    }
    return stored.has(path) ? answer(stored.get(path)) : answer({ code: 'error.generic', error: 'Not in this test' }, 404)
  })
  return {
    sent,
    hold() {
      gate = new Promise((resolve) => (open = resolve))
    },
    release: () => open(),
  }
}

/** Away from every default, so a save that drops a field is caught. */
export const downloadRecord = {
  concurrentChapters: 3,
  retryEnabled: true,
  retryMaxAttempts: 7,
  smartDownloadChaptersLeft: 4,
  smartDownloadChapters: 12,
  itemTimeoutMinutes: 45,
  useHardlinks: false,
  bulkHoldThreshold: 9,
  strayChapterLimit: 33,
  sourceOrder: 'quality',
  scoutOnMatch: true,
  adaptiveRefresh: false,
  removeCompleted: 'afterseeding',
  removeData: false,
  volumeFirst: true,
  sourceDiscovery: false,
  volumeSubstitution: true,
}
