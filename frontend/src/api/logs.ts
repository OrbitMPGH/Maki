import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiPut, useApiQuery } from './apiHelpers'
import { api, getInitialize } from './client'

export type LogLevelCode = 'VRB' | 'DBG' | 'INF' | 'WRN' | 'ERR' | 'FTL'

export interface LogEntry {
  id: number
  time: string
  level: LogLevelCode
  component: string
  message: string
  exception?: string | null
}

export interface LogPage {
  entries: LogEntry[]
  latestId: number
  total: number
  components: string[]
  /** Changes when the server restarts, since live ids restart with it. */
  runId?: string | null
  truncated?: boolean
}

export interface LogFileInfo {
  name: string
  size: number
  modified: string
  main: boolean
}

export type LogLevelName = 'Verbose' | 'Debug' | 'Information' | 'Warning' | 'Error' | 'Fatal'
export type HttpRequestLogMode = 'Off' | 'Minimal' | 'Full'

export interface LogSettings {
  level: LogLevelName
  httpRequests: HttpRequestLogMode
  slowRequestMs: number
  fileSizeMb: number
  retainedFiles: number
  accessLog: boolean
  accessLogRunning?: boolean
  logDir?: string
}

export interface LogQuery {
  minLevel?: LogLevelCode
  component?: string
  search?: string
}

function queryString(params: Record<string, string | number | undefined>) {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== '') search.set(key, String(value))
  }
  const text = search.toString()
  return text ? `?${text}` : ''
}

export function fetchLiveLogs(after: number, runId: string | undefined, query: LogQuery) {
  return api<LogPage>(`/logs/live${queryString({ after, runId, ...query })}`)
}

export function fetchLogFile(name: string, query: LogQuery) {
  return api<LogPage>(`/logs/files/${encodeURIComponent(name)}${queryString({ ...query })}`)
}

export function useLogFiles(enabled: boolean) {
  return useApiQuery<LogFileInfo[]>(['logs', 'files'], '/logs/files', { enabled })
}

export function useLogSettings() {
  return useApiQuery<LogSettings>(['logs', 'settings'], '/logs/settings')
}

export function useSaveLogSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    // One after the other, each over what the last one stored: the card's rows save on their own.
    scope: { id: 'log-settings' },
    meta: { silent: true },
    mutationFn: (patch: Partial<LogSettings>) =>
      apiPut<LogSettings>('/logs/settings', { ...queryClient.getQueryData<LogSettings>(['logs', 'settings']), ...patch }),
    onSuccess: (saved) => queryClient.setQueryData(['logs', 'settings'], saved),
  })
}

/**
 * Downloads one log file, or every file as a zip when `name` is omitted. A plain link, so the
 * browser streams it to disk rather than holding the whole zip in memory first; the session cookie
 * authenticates it.
 */
export async function downloadLogs(name?: string): Promise<void> {
  const init = await getInitialize()
  const path = name ? `/logs/files/${encodeURIComponent(name)}/download` : '/logs/download'
  const a = document.createElement('a')
  a.href = `${init.apiRoot}${path}`
  a.download = ''
  document.body.appendChild(a)
  a.click()
  a.remove()
}
