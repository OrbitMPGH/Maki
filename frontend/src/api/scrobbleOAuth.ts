import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'

const OAUTH_ERRORS: Record<string, MessageDescriptor> = {
  cancelled: msg`The tracker sign-in was cancelled or returned no code`,
  stateMismatch: msg`The tracker sign-in expired. Connect again.`,
  userMismatch: msg`This connection was started from another account. Sign in as that account and connect again.`,
  unknownService: msg`That tracker is not supported`,
  exchangeFailed: msg`The tracker did not accept the sign-in. Connect again.`,
}

const GENERIC = msg`Could not connect the tracker`
const OAUTH_TRACKERS: Record<string, string> = { anilist: 'AniList', mal: 'MyAnimeList' }

export const scrobbleOAuthErrorLabel = (code: string): MessageDescriptor =>
  Object.hasOwn(OAUTH_ERRORS, code) ? OAUTH_ERRORS[code] : GENERIC

export const scrobbleOAuthTrackerName = (service: string): string | undefined =>
  Object.hasOwn(OAUTH_TRACKERS, service) ? OAUTH_TRACKERS[service] : undefined
