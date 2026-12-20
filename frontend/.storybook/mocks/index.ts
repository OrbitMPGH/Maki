import { http, HttpResponse, type HttpHandler } from 'msw'
import { sharedHandlers } from './shared'
import { homeHandlers } from './home'
import { libraryHandlers } from './library'
import { seriesHandlers } from './series'
import { discoverHandlers } from './discover'
import { settingsHandlers } from './settings'
import { operationsHandlers } from './operations'
import { insightsHandlers } from './insights'
import { shellHandlers } from './shell'
import { entryHandlers } from './entry'
import { notesHandlers } from './notes'
import { shortlistHandlers } from './shortlist'
import { discoverWeeklyHandlers } from './discoverWeekly'

export const unmockedRequests: string[] = []
const catchAll: HttpHandler[] = [
  http.all('/api/*', ({ request }) => {
    const { pathname, search } = new URL(request.url)
    unmockedRequests.push(`${request.method} ${pathname}${search}`)
    return HttpResponse.json({ code: 'error.storybook.unmocked', error: `Not mocked: ${request.method} ${pathname}` }, { status: 501 })
  }),
  http.post('/signalr/*', () => new Promise<never>(() => {})),
]
export const defaultHandlers: HttpHandler[] = [
  ...sharedHandlers, ...homeHandlers, ...libraryHandlers, ...seriesHandlers, ...discoverHandlers, ...settingsHandlers, ...operationsHandlers,
  ...insightsHandlers, ...shellHandlers, ...entryHandlers, ...notesHandlers, ...shortlistHandlers, ...discoverWeeklyHandlers, ...catchAll,
]
