import type { HttpHandler } from 'msw'
import { healthHandlers } from './operations/health'
import { importHandlers } from './operations/import'
import { needsYouHandlers } from './operations/needsYou'
import { queueHandlers } from './operations/queue'
import { requestsHandlers } from './operations/requests'
import { upcomingHandlers } from './operations/upcoming'

export const operationsHandlers: HttpHandler[] = [
  ...needsYouHandlers,
  ...queueHandlers,
  ...requestsHandlers,
  ...importHandlers,
  ...healthHandlers,
  ...upcomingHandlers,
]
