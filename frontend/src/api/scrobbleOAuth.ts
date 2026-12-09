import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'

/**
 * What the server's `ScrobbleOAuthCodes` mean. The tracker OAuth callback redirects to `/scrobble`
 * with one of these codes, never a sentence, so a crafted link can't put text of its own in a toast.
 */
const OAUTH_ERRORS: Record<string, MessageDescriptor> = {
  cancelled: msg`The tracker sign-in was cancelled or returned no code`,
  stateMismatch: msg`The tracker sign-in expired. Connect again.`,
  userMismatch: msg`This connection was started from another account. Sign in as that account and connect again.`,
  unknownService: msg`That tracker is not supported`,
  exchangeFailed: msg`The tracker did not accept the sign-in. Connect again.`,
}

const GENERIC = msg`Could not connect the tracker`

/** The trackers the callback connects by OAuth; `?connected=` is ignored for anything else. */
const OAUTH_TRACKERS: Record<string, string> = {
  anilist: 'AniList',
  mal: 'MyAnimeList',
}

export function scrobbleOAuthErrorLabel(code: string): MessageDescriptor {
  return Object.hasOwn(OAUTH_ERRORS, code) ? OAUTH_ERRORS[code] : GENERIC
}

export function scrobbleOAuthTrackerName(service: string): string | undefined {
  return Object.hasOwn(OAUTH_TRACKERS, service) ? OAUTH_TRACKERS[service] : undefined
}
