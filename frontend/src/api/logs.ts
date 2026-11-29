import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { t as now } from '@lingui/core/macro'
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

export function fetchLiveLogs(after: number, query: LogQuery) {
  return api<LogPage>(`/logs/live${queryString({ after, ...query })}`)
}

export function fetchLogFile(name: string, query: LogQuery) {
  return api<LogPage>(`/logs/files/${encodeURIComponent(name)}${queryString({ ...query })}`)
}

export function useLogFiles(enabled: boolean) {
  return useQuery({
    queryKey: ['logs', 'files'],
    queryFn: () => api<LogFileInfo[]>('/logs/files'),
    enabled,
  })
}

export function useLogSettings() {
  return useQuery({
    queryKey: ['logs', 'settings'],
    queryFn: () => api<LogSettings>('/logs/settings'),
  })
}

export function useSaveLogSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (settings: LogSettings) =>
      api<LogSettings>('/logs/settings', { method: 'PUT', body: JSON.stringify(settings) }),
    onSuccess: (saved) => queryClient.setQueryData(['logs', 'settings'], saved),
  })
}

/** Downloads one log file, or every file as a zip when `name` is omitted. */
export async function downloadLogs(name?: string): Promise<void> {
  const init = await getInitialize()
  const path = name ? `/logs/files/${encodeURIComponent(name)}/download` : '/logs/download'
  const res = await fetch(`${init.apiRoot}${path}`, { credentials: 'same-origin' })
  if (!res.ok) throw new Error(now`Download failed (${res.status})`)
  const disposition = res.headers.get('Content-Disposition') ?? ''
  const fileName = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)?.[1] ?? name ?? 'maki-logs.zip'
  const blob = await res.blob()
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = decodeURIComponent(fileName)
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}
