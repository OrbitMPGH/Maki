import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Link } from 'react-router-dom'
import { SettingsGroupTitle } from '../../components/settings/SettingsGroupTitle'
import { useQueryClient } from '@tanstack/react-query'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import {
  Button,
  Code,
  Group,
  List,
  Stack,
  Switch,
  Text,
} from '@mantine/core'
import { IconBookFilled, IconBooks, IconPlugConnected, IconRefresh } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { useReportUnsaved } from '../../components/settings/SaveButton'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { SettingsSummary } from './SettingsGroup'
import { SettingsSection } from './SettingsSection'
import { kavitaSummary } from './readingSummaries'
import { useAuth } from '../../auth/AuthProvider'
import { useOpdsSettings, useRotateOpdsToken, useSaveOpdsSettings } from '../../api/hooks'
import {
  useKavitaReadImport,
  useReaderSettings,
  useReaderUsed,
  useSaveReaderSettings,
  type KavitaLiveStatus,
} from '../../api/reader'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { Modal } from '../../components/ui/Modal'
import { MonoValue } from '../../components/ui/MonoValue'
import { MintPasswordField, RecentSignInNotice, useMintConfirmation } from '../../components/settings/MintConfirmation'
import { Callout } from '../../components/ui/Callout'

/**
 * Keeping Maki's reader and Kavita in step. The reader's own settings live on the Reader card
 * (ReadingProfilesSection); this is only the two Kavita actions that used to sit underneath them.
 */
export function KavitaSyncSection() {
  const { t } = useLingui()
  const query = useReaderSettings()
  const { data: settings } = query
  const { mutateAsync } = useSaveReaderSettings({ silent: true })
  const { me } = useAuth()
  const { data: readerUsed } = useReaderUsed()
  const push = useInstantSave({
    value: settings?.pushToKavita ?? false,
    save: (pushToKavita) => mutateAsync({ pushToKavita }),
  })

  // Push-back and the read-status import are only meaningful for the account Kavita is bound to:
  // pushing somebody else's read would land the echo in a different high-water row and count every
  // chapter into Rewind twice.
  const ownsKavita = settings?.kavitaUserId != null && settings.kavitaUserId === me?.id

  if (!readerUsed?.kavita) return null

  return (
    <SettingsSection
      id="kavita-sync"
      title={<Trans>Kavita read status</Trans>}
      icon={IconPlugConnected}
      summary={
        <SettingsSummary query={query}>
          {() =>
            ownsKavita
              ? kavitaSummary({ push: push.value, pull: settings.pullFromKavita ?? false, live: settings.kavitaLive })
              : t`Belongs to another Maki account`
          }
        </SettingsSummary>
      }
      description={<Trans>Only for series matched to a Kavita series.</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Send read marks to Kavita`}
          cue={push.cue}
          disabled={!settings || (!ownsKavita && t`Kavita's reading belongs to another Maki account.`)}
          control={<Switch checked={push.value} onChange={(e) => push.change(e.currentTarget.checked)} />}
        />
        {ownsKavita ? <KavitaLiveReadRow /> : null}
      </SettingsRows>

      {ownsKavita ? (
        <SettingsRowsBlock>
          <KavitaReadImportControl />
        </SettingsRowsBlock>
      ) : null}
    </SettingsSection>
  )
}

/**
 * Live pull from Kavita. Kavita only pushes progress events to admins, so a non-admin API key is
 * the one failure worth explaining; everything else falls back to the regular sync anyway.
 */
function KavitaLiveReadRow() {
  const { t } = useLingui()
  const { data: settings } = useReaderSettings()
  const { mutateAsync } = useSaveReaderSettings({ silent: true })
  const queryClient = useQueryClient()
  const pull = useInstantSave({
    value: settings?.pullFromKavita ?? false,
    save: (pullFromKavita) => mutateAsync({ pullFromKavita }),
  })
  const enabled = settings?.pullFromKavita ?? false
  const status = settings?.kavitaLive

  // The connection settles a moment after the switch flips, so refetch until it does.
  const settling = enabled && status !== 'Connected' && status !== 'NotAdmin'
  // Backs off after 30 s so a Kavita that stays down is not polled every few seconds forever.
  useEffect(() => {
    if (!settling) return
    const startedAt = Date.now()
    let id: ReturnType<typeof setTimeout>
    const tick = () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'reader'] })
      id = setTimeout(tick, Date.now() - startedAt < 30_000 ? 3000 : 30_000)
    }
    id = setTimeout(tick, 3000)
    return () => clearTimeout(id)
  }, [settling, queryClient])

  return (
    <SettingRow
      label={t`Take read marks from Kavita as they happen`}
      hint={enabled && status ? <KavitaLiveStatusText status={status} /> : undefined}
      cue={pull.cue}
      disabled={!settings}
      control={<Switch checked={pull.value} onChange={(e) => pull.change(e.currentTarget.checked)} />}
    />
  )
}

function KavitaLiveStatusText({ status }: { status: KavitaLiveStatus }) {
  if (status === 'Connected') {
    return (
      <Text span inherit c="var(--ok)">
        <Trans>Connected to Kavita.</Trans>
      </Text>
    )
  }
  if (status === 'Connecting' || status === 'Off') return <Trans>Connecting to Kavita…</Trans>
  return (
    <Text span inherit c="var(--danger)">
      {status === 'NotAdmin' ? (
        <Trans>
          Kavita only sends reading updates to admin accounts. Use an API key from a Kavita admin
          under Integrations.
        </Trans>
      ) : (
        <Trans>Can't reach Kavita right now. Maki keeps retrying, and the scrobble sync still catches up.</Trans>
      )}
    </Text>
  )
}

/**
 * OPDS is off until switched on, and enabling it is what mints the token, so the URL box only
 * appears once there is something real to copy.
 */
export function OpdsSection() {
  const { t } = useLingui()
  const query = useOpdsSettings()
  const { data: opds } = query
  // The modal's save, which can be refused for its password and then says so in a toast.
  const enableFirst = useSaveOpdsSettings()
  const { mutateAsync } = useSaveOpdsSettings({ silent: true })
  const rotate = useRotateOpdsToken()
  const [rotateModalOpen, setRotateModalOpen] = useState(false)
  const [enableModalOpen, setEnableModalOpen] = useState(false)
  const [password, setPassword] = useState('')
  const mint = useMintConfirmation()

  // The token itself is never stored, only its SHA-256 digest, so the full feed URL exists exactly
  // once, in the response that minted it. Held here until the reader is done with it; after that
  // the only way to get a URL again is to regenerate, which is the same deal as any API key.
  const [revealedPath, setRevealedPath] = useState<string | null>(null)
  useReportUnsaved(revealedPath !== null)
  const regenerate = useRef<HTMLButtonElement>(null)
  const copied = () => {
    setRevealedPath(null)
    requestAnimationFrame(() => regenerate.current?.focus({ preventScroll: true }))
  }

  const enabled = opds?.enabled ?? false
  const catalogue = useInstantSave({ value: enabled, save: (next) => mutateAsync({ enabled: next }) })
  const trackProgress = useInstantSave({
    value: opds?.trackProgress ?? true,
    save: (next) => mutateAsync({ trackProgress: next }),
  })
  const komga = useInstantSave({ value: opds?.komga ?? false, save: (next) => mutateAsync({ komga: next }) })
  const off = !opds || (!enabled && t`Turn on the OPDS catalogue first.`)
  // The server emits a relative path on purpose (it can't know the host behind a reverse proxy),
  // so the address the user actually pastes is assembled here.
  const feedUrl = revealedPath ? `${window.location.origin}${revealedPath}` : null
  // Komga apps take the same token on its own, as their API key.
  const token = revealedPath ? revealedPath.split('/').pop() || null : null
  const komgaAddress = `${window.location.origin}/komga`

  const closePasswordModals = () => {
    setRotateModalOpen(false)
    setEnableModalOpen(false)
    setPassword('')
  }

  return (
    <SettingsSection
      id="opds"
      title={<Trans>Reading apps (OPDS)</Trans>}
      icon={IconBooks}
      summary={<SettingsSummary query={query}>{() => (catalogue.value ? t`On` : t`Off`)}</SettingsSummary>}
      description={
        <Trans>For reading apps like Panels, KOReader and Mihon.</Trans>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Enable the OPDS catalogue`}
          hint={t`Anyone with the feed URL can read everything your account can.`}
          cue={catalogue.cue}
          disabled={!opds}
          control={
            <Switch
              checked={catalogue.value}
              onChange={(e) => {
                // The first time asks for the password and makes the token.
                if (e.currentTarget.checked && !opds?.hasToken) setEnableModalOpen(true)
                else catalogue.change(e.currentTarget.checked)
              }}
            />
          }
        />
      </SettingsRows>

      {enabled && (
        <SettingsRowsBlock>
          <SettingsGroupTitle mb={4}>
            <Trans>Feed URL</Trans>
          </SettingsGroupTitle>
          {feedUrl ? (
            <>
              <MonoValue value={feedUrl} copy wrap />
              <Callout
                tone="warn"
                role="alert"
                mt="xs"
                actions={
                  <Button variant="default" size="xs" onClick={copied}>
                    <Trans>I have copied it</Trans>
                  </Button>
                }
              >
                <Trans>
                  Copy this now. It can't be shown again; if you lose it, regenerate.
                </Trans>
              </Callout>
              <Text size="xs" c="var(--ink-3)" mt={4}>
                <Trans>From outside your network, replace the host with the address you use there.</Trans>
              </Text>
            </>
          ) : (
            <Group gap="xs" wrap="nowrap">
              <Code>{opds?.tokenPrefix ? `${opds.tokenPrefix}…` : t`none yet`}</Code>
              <Button
                ref={regenerate}
                size="compact-xs"
                variant="light"
                color="var(--danger)"
                leftSection={<IconRefresh size={16} />}
                onClick={() => setRotateModalOpen(true)}
              >
                <Trans>Regenerate</Trans>
              </Button>
            </Group>
          )}
        </SettingsRowsBlock>
      )}

      <SettingsRows>
        <SettingRow
          label={t`Track reading progress from OPDS`}
          hint={t`Turn it off if an app reports progress you didn't make.`}
          cue={trackProgress.cue}
          disabled={off}
          control={
            <Switch checked={trackProgress.value} onChange={(e) => trackProgress.change(e.currentTarget.checked)} />
          }
        />
        <SettingRow
          label={t`Komga-compatible API`}
          hint={t`For apps that only connect to Komga, like Tachimanga.`}
          cue={komga.cue}
          disabled={off}
          control={<Switch checked={komga.value} onChange={(e) => komga.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>

      {enabled && komga.value && (
        <SettingsRowsBlock>
          <Stack gap={6}>
            <Group gap="xs" wrap="nowrap">
              <SettingsGroupTitle>
                <Trans>Server address</Trans>
              </SettingsGroupTitle>
              <MonoValue value={komgaAddress} copy wrap />
            </Group>
            {token && (
              <Group gap="xs" wrap="nowrap">
                <SettingsGroupTitle>
                  <Trans>API key</Trans>
                </SettingsGroupTitle>
                <MonoValue value={token} copy wrap />
              </Group>
            )}
            <Text size="xs" c="var(--ink-3)">
              {token ? (
                <Trans>
                  Enter the API key in the app, or any username with the API key as the password.
                </Trans>
              ) : (
                <Trans>
                  The API key is the last part of your feed URL, after /opds/. Enter it in the app,
                  or use any username with the API key as the password.
                </Trans>
              )}
            </Text>
          </Stack>
        </SettingsRowsBlock>
      )}

      <Modal
        opened={enableModalOpen}
        onClose={closePasswordModals}
        title={
          <ModalHeading
            title={t`Enable the OPDS catalogue`}
          />
        }
      >
        <Stack
          component="form"
          onSubmit={(e: FormEvent) => {
            e.preventDefault()
            if (!mint.ready(password)) return
            enableFirst.mutate(
              { enabled: true, password: password || undefined },
              {
                onSuccess: (result) => {
                  // The one save that makes the token, so the one that reveals the URL.
                  if (result.feedUrl) setRevealedPath(result.feedUrl)
                  closePasswordModals()
                },
              },
            )
          }}
        >
          {mint.needsPassword && <MintPasswordField value={password} onChange={setPassword} />}
          {mint.signInStale && <RecentSignInNotice canSignInAgain={mint.canSignInAgain} anchor="opds" />}
          <ModalFooter>
            <Button variant="default" onClick={closePasswordModals}>
              <Trans>Cancel</Trans>
            </Button>
            <Button type="submit" loading={enableFirst.isPending} disabled={!mint.ready(password)}>
              <Trans>Enable</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>

      <Modal
        opened={rotateModalOpen}
        onClose={closePasswordModals}
        title={
          <ModalHeading
            title={t`Regenerate OPDS token`}
            description={
              <Trans>
                The current feed URL stops working immediately. Every app using it needs the new
                one.
              </Trans>
            }
          />
        }
      >
        <Stack
          component="form"
          onSubmit={(e: FormEvent) => {
            e.preventDefault()
            if (!mint.ready(password)) return
            rotate.mutate(password, {
              onSuccess: (result) => {
                closePasswordModals()
                // The only moment the new URL exists in a readable form.
                setRevealedPath(result.feedUrl)
                notifications.show({ message: now`New OPDS feed URL generated`, color: 'var(--ok)' })
              },
            })
          }}
        >
          {mint.needsPassword && <MintPasswordField value={password} onChange={setPassword} />}
          {mint.signInStale && <RecentSignInNotice canSignInAgain={mint.canSignInAgain} anchor="opds" />}
          <ModalFooter>
            <Button variant="default" onClick={closePasswordModals}>
              <Trans>Cancel</Trans>
            </Button>
            <Button
              type="submit"
              color="var(--danger-fill)"
              loading={rotate.isPending}
              disabled={!mint.ready(password)}
            >
              <Trans>Regenerate</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>
    </SettingsSection>
  )
}

/**
 * KOReader's "Progress sync" plugin talking to Maki's kosync endpoint. It signs in with the OPDS
 * token, so this only has instructions to give once the catalogue is on.
 */
export function KoreaderSyncSection() {
  const { t } = useLingui()
  const query = useOpdsSettings()
  const { data: opds } = query
  const serverUrl = `${window.location.origin}/api/v1/kosync`
  const enabled = opds?.enabled ?? false
  const feedPath = '/api/v1/opds/'

  return (
    <SettingsSection
      id="koreader-sync"
      title={<Trans>KOReader sync</Trans>}
      icon={IconBookFilled}
      summary={<SettingsSummary query={query}>{() => (enabled ? t`Set up in KOReader` : t`Needs the OPDS catalogue`)}</SettingsSummary>}
    >
      {!enabled ? (
        <Group justify="space-between">
          <Text size="sm" c="var(--ink-3)">
            <Trans>Turn on the OPDS catalogue first. KOReader signs in with its token.</Trans>
          </Text>
          <Button component={Link} to="/settings?tab=reading&s=opds" variant="default" size="xs">
            <Trans>Open Reading apps (OPDS)</Trans>
          </Button>
        </Group>
      ) : (
        <Stack gap="md">
          <div>
            <SettingsGroupTitle mb={4}>
              <Trans>Sync server</Trans>
            </SettingsGroupTitle>
            <MonoValue value={serverUrl} copy wrap />
          </div>

          <List type="ordered" size="sm" spacing={6}>
            <List.Item>
              <Trans>
                With a book open in KOReader, go to Tools, then Progress sync, then Custom sync
                server, and enter the address above.
              </Trans>
            </List.Item>
            <List.Item>
              <Trans>
                Choose Register / Login. The username is your OPDS token, the part of the feed URL
                after <Code>{feedPath}</Code>. Type anything as the password; Maki doesn't use it.
              </Trans>
            </List.Item>
            <List.Item>
              <Trans>Set Document matching method to Binary.</Trans>
            </List.Item>
          </List>

          <Text size="xs" c="var(--ink-3)">
            <Trans>Regenerating the OPDS token signs KOReader out too.</Trans>
          </Text>
        </Stack>
      )}
    </SettingsSection>
  )
}

function KavitaImportResultSummary({
  result,
}: {
  result: {
    seriesMatched: number
    chaptersMarked: number
    seriesUnmatched: number
    seriesFailed: number
    failedTitles: string[]
  }
}) {
  const { chaptersMarked, seriesMatched, seriesUnmatched, seriesFailed, failedTitles } = result

  // Capped so one huge Kavita library can't turn this line into a wall of titles; the rest are
  // named only by count, in a suffix that still needs its own plural forms.
  const shownTitles = failedTitles.slice(0, 5)
  const moreCount = failedTitles.length - shownTitles.length
  const titles =
    moreCount > 0
      ? `${shownTitles.join(', ')} ${plural(moreCount, { one: '+# more', other: '+# more' })}`
      : shownTitles.join(', ')

  return (
    <Stack gap={2}>
      <Text size="xs" c="var(--ink-3)">
        {seriesUnmatched > 0 ? (
          <Trans>
            <Plural value={chaptersMarked} one="# chapter" other="# chapters" /> marked read across{' '}
            <Plural value={seriesMatched} one="# series" other="# series" />,{' '}
            <Plural value={seriesUnmatched} one="# Kavita series" other="# Kavita series" /> unmatched
          </Trans>
        ) : (
          <Trans>
            <Plural value={chaptersMarked} one="# chapter" other="# chapters" /> marked read across{' '}
            <Plural value={seriesMatched} one="# series" other="# series" />
          </Trans>
        )}
      </Text>
      {seriesFailed > 0 && (
        <Text size="xs" c="var(--danger)">
          {titles ? (
            <Trans>
              Could not read progress for{' '}
              <Plural value={seriesFailed} one="# series" other="# series" />: {titles}
            </Trans>
          ) : (
            <Trans>
              Could not read progress for <Plural value={seriesFailed} one="# series" other="# series" />
            </Trans>
          )}
        </Text>
      )}
    </Stack>
  )
}

function KavitaReadImportControl() {
  const { status, start } = useKavitaReadImport()
  const result = status?.result

  return (
    <div>
      <SettingsGroupTitle mb={4}>
        <Trans>Import read status from Kavita</Trans>
      </SettingsGroupTitle>
      <Text size="xs" c="var(--ink-3)" mb="sm">
        <Trans>Safe to rerun, it never unmarks anything.</Trans>
      </Text>
      {/* The result goes under the button whatever its length, so the card keeps one shape. */}
      <Stack gap="xs" align="flex-start">
        <Button
          variant="light"
          loading={status?.running ?? false}
          onClick={() => start.mutate()}
        >
          <Trans>Import read status</Trans>
        </Button>
        {status?.running && (
          <Text size="xs" c="var(--ink-3)">
            <Trans>Reading progress from Kavita…</Trans>
          </Text>
        )}
        {!status?.running && status?.error && (
          <Text size="xs" c="var(--danger)">
            {status.error}
          </Text>
        )}
        {!status?.running && !status?.error && result && <KavitaImportResultSummary result={result} />}
      </Stack>
    </div>
  )
}

