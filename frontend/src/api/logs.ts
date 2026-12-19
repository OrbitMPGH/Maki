import { api, apiPut, getInitialize, qs } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export type LogLevelCode = 'VRB' | 'DBG' | 'INF' | 'WRN' | 'ERR' | 'FTL'
export type LogLevelName = 'Verbose' | 'Debug' | 'Information' | 'Warning' | 'Error' | 'Fatal'
export type HttpRequestLogMode = 'Off' | 'Minimal' | 'Full'

export interface LogEntry {
  id: number; time: string; level: LogLevelCode; component: string; message: string; exception?: string | null
}

export interface LogPage {
  entries: LogEntry[]; latestId: number; total: number; components: string[]
  runId?: string | null; truncated?: boolean
}

export interface LogFileInfo { name: string; size: number; modified: string; main: boolean }

export interface LogSettings {
  level: LogLevelName; httpRequests: HttpRequestLogMode; slowRequestMs: number
  fileSizeMb: number; retainedFiles: number; accessLog: boolean; accessLogRunning?: boolean; logDir?: string
}

export interface LogQuery { minLevel?: LogLevelCode; component?: string; search?: string }

export const fetchLiveLogs = (after: number, runId: string | undefined, query: LogQuery) =>
  api<LogPage>(`/logs/live${qs({ after, runId, ...query })}`)

export const fetchLogFile = (name: string, query: LogQuery) =>
  api<LogPage>(`/logs/files/${encodeURIComponent(name)}${qs({ ...query })}`)

export const useLogFiles = (enabled: boolean) => useApiQuery<LogFileInfo[]>(['logs', 'files'], '/logs/files', { enabled })
export const useLogSettings = () => useApiQuery<LogSettings>(['logs', 'settings'], '/logs/settings')

export const useSaveLogSettings = () =>
  useApiMutation((settings: LogSettings) => apiPut<LogSettings>('/logs/settings', settings), {
    setQuery: ['logs', 'settings'],
  })

export async function downloadLogs(name?: string): Promise<void> {
  const init = await getInitialize()
  const a = document.createElement('a')
  a.href = `${init.apiRoot}${name ? `/logs/files/${encodeURIComponent(name)}/download` : '/logs/download'}`
  a.download = ''
  document.body.appendChild(a)
  a.click()
  a.remove()
}
