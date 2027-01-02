import { useEffect, useReducer, useState, type ReactNode } from 'react'
import { SettingsGroupTitle } from './SettingsGroupTitle'
import {
  Button,
  Code,
  Skeleton,
  Stack,
  Switch,
  Text,
  TextInput,
} from '@mantine/core'
import { IconLock, IconWorld } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import {
  useOidcSettings,
  useSaveOidcSettings,
  useSaveSecuritySettings,
  useSaveSignInPageSettings,
  useSecuritySettings,
  useSignInPageSettings,
  type OidcSettings,
  type SecuritySettings,
} from '../../api/auth'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { SettingsSummary } from '../../pages/settings/SettingsGroup'
import { isLoopback, isPlainHttp } from './pageAddress'
import { MonoValue } from '../ui/MonoValue'
import { Note } from '../ui/Note'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { EmptyState } from '../ui/EmptyState'
import { ListError, listState, type ListQuery } from '../ui/ListState'
import { useSliceSync } from '../../pages/settings/sharedRecord'
import { SettingsNumberInput } from './SettingsNumberInput'
import { SettingRow } from './SettingRow'
import { SettingsRow, SettingsRows, SettingsRowsBlock } from './SettingsRow'
import { useInstantSave, type SaveCueState } from './useInstantSave'
import { useHostInfo, useRestartMaki, useSetNetworkAccess } from '../../api/hooks'

/**
 * Instance security settings. Admin-only.
 *
 * Every value here configures something the host builds once at startup: the session cookie's Secure
 * flag, HSTS, the trusted-proxy list, the lockout thresholds. A change needs a restart. The card
 * says so rather than pretending otherwise: silently requiring a restart is how someone concludes the
 * setting does nothing.
 *
 * One record backs two cards, Sign-in policy and Network. Each saves only its own fields, so saving
 * one never reverts the other.
 */
type LockoutSlice = Pick<SecuritySettings, 'lockoutMaxAttempts' | 'lockoutMinutes' | 'sessionDays'>
type NetworkSlice = Pick<SecuritySettings, 'requireHttps' | 'trustedProxies'>

function useSecuritySlice<S extends object>(pick: (s: SecuritySettings) => S) {
  const query = useSecuritySettings()
  const { data } = query
  const save = useSaveSecuritySettings()
  const [draft, setDraft] = useState<S | null>(null)
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const slice = data && pick(data)

  useSliceSync(slice, setDraft, discarded)

  const dirty = slice !== undefined && draft !== null && JSON.stringify(draft) !== JSON.stringify(slice)
  const commit = () => {
    if (draft) save.mutate(draft)
  }
  return {
    draft,
    saved: slice,
    setDraft,
    dirty,
    saving: save.isPending,
    saveError: save.error,
    savedAt: save.isSuccess ? save.submittedAt : 0,
    discard: () => {
      discard()
      save.reset()
    },
    commit,
    query,
  }
}

export function SecuritySection() {
  const { t } = useLingui()
  const { draft, saved, setDraft, dirty, saving, saveError, savedAt, discard, commit, query } = useSecuritySlice<LockoutSlice>((s) => ({
    lockoutMaxAttempts: s.lockoutMaxAttempts,
    lockoutMinutes: s.lockoutMinutes,
    sessionDays: s.sessionDays,
  }))

  if (!draft) {
    return (
      <SecurityCardShell
        id="security"
        title={<Trans>Sign-in policy</Trans>}
        description={<Trans>Changes take effect after Maki restarts.</Trans>}
        bodyHeight={121}
        query={query}
        errorTitle={t`Couldn't load the sign-in policy`}
      />
    )
  }

  return (
    <SettingsSection
      id="security"
      title={<Trans>Sign-in policy</Trans>}
      description={<Trans>Changes take effect after Maki restarts.</Trans>}
      dirty={dirty}
      unsaved={[
        draft.lockoutMaxAttempts !== saved?.lockoutMaxAttempts && t`Failed sign-ins before lockout`,
        draft.lockoutMinutes !== saved?.lockoutMinutes && t`Lockout duration (minutes)`,
        draft.sessionDays !== saved?.sessionDays && t`Session lifetime (days)`,
      ].filter((name) => name !== false)}
      saving={saving}
      saveError={saveError}
      savedAt={savedAt}
      onDiscard={discard}
      onSave={commit}
      panelProps={{ p: 0 }}
    >
      <div className="policy-strip">
        <SettingsNumberInput
          label={t`Failed sign-ins before lockout`}
          description={<Trans>Set to <Code>0</Code> to disable lockout.</Trans>}
          min={0}
          max={1000}
          value={draft.lockoutMaxAttempts}
          onChange={(v) => setDraft({ ...draft, lockoutMaxAttempts: v })}
        />
        <SettingsNumberInput
          label={t`Lockout duration (minutes)`}
          min={1}
          max={10080}
          value={draft.lockoutMinutes}
          onChange={(v) => setDraft({ ...draft, lockoutMinutes: v })}
        />
        <SettingsNumberInput
          label={t`Session lifetime (days)`}
          description={t`Sliding: activity extends it.`}
          min={1}
          max={3650}
          value={draft.sessionDays}
          onChange={(v) => setDraft({ ...draft, sessionDays: v })}
        />
      </div>
      <div className="policy-foot">
        <IconLock size={16} aria-hidden />
        <span>
          {draft.lockoutMaxAttempts > 0 ? (
            <>
              <Plural
                value={draft.lockoutMaxAttempts}
                one="Lock after # failed sign-in"
                other="Lock after # failed sign-ins"
              />{' '}
              <Plural value={draft.lockoutMinutes} one="for # minute" other="for # minutes" />
            </>
          ) : (
            <Trans>Lockout is off</Trans>
          )}
          ;{' '}
          <Plural value={draft.sessionDays} one="sessions last # day" other="sessions last # days" />
        </span>
      </div>
    </SettingsSection>
  )
}

/**
 * The card's frame while its record loads, so a deep link has a target to scroll to. If the record
 * failed to load, the frame stays and says so.
 */
function SecurityCardShell({
  id,
  title,
  description,
  bodyHeight = 36,
  query,
  errorTitle,
}: {
  id: string
  title: ReactNode
  description?: ReactNode
  /** The loaded card's inner height, so the card does not grow when its record arrives. */
  bodyHeight?: number
  query: ListQuery
  errorTitle: string
}) {
  return (
    <SettingsSection id={id} title={title} description={description}>
      <SecurityCardWait bodyHeight={bodyHeight} query={query} errorTitle={errorTitle} />
    </SettingsSection>
  )
}

function SecurityCardWait({ bodyHeight, query, errorTitle }: { bodyHeight: number; query: ListQuery; errorTitle: string }) {
  const { t } = useLingui()
  const phase = listState(query)
  if (phase === 'error') {
    return <ListError title={errorTitle} error={query.error} onRetry={query.refetch} retrying={query.isFetching} />
  }
  if (phase === 'offline') return <EmptyState compact title={t`Not available offline`} />
  return <Skeleton height={bodyHeight} radius="md" className="delayed-fallback" />
}

/** What a signed-out visitor sees behind the sign-in form. Read on every load of the sign-in page. */
export function SignInPageSection() {
  const { t } = useLingui()
  const query = useSignInPageSettings()
  const { data } = query
  const { mutateAsync } = useSaveSignInPageSettings()
  const covers = useInstantSave({
    value: data?.coverMosaic ?? false,
    save: (coverMosaic) => mutateAsync({ coverMosaic }),
  })

  if (!data) {
    return (
      <SecurityCardShell
        id="signin-page"
        title={<Trans>Sign-in page</Trans>}
        bodyHeight={26}
        query={query}
        errorTitle={t`Couldn't load the sign-in page settings`}
      />
    )
  }

  return (
    <SettingsSection
      id="signin-page"
      title={<Trans>Sign-in page</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={<Trans>Show covers from the library</Trans>}
          hint={<Trans>Up to 24 Safe covers, blurred.</Trans>}
          cue={covers.cue}
          control={<Switch checked={covers.value} onChange={(e) => covers.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/** Stored by Save rather than at once, but it still only counts after a restart. */
const WAITS_FOR_RESTART: SaveCueState = { phase: 'idle', waitsForRestart: true, hold: () => {}, release: () => {} }

export function NetworkSection() {
  const { t } = useLingui()
  const { draft, saved, setDraft, dirty, saving, saveError, savedAt, discard, commit, query } = useSecuritySlice<NetworkSlice>((s) => ({
    requireHttps: s.requireHttps,
    trustedProxies: s.trustedProxies,
  }))
  const [confirmingHttps, setConfirmingHttps] = useState(false)
  const hostQuery = useHostInfo()
  const { data: host } = hostQuery
  const setNetworkAccess = useSetNetworkAccess()
  const restart = useRestartMaki()
  const [allowNetwork, setAllowNetwork] = useState<boolean | null>(null)
  const configuredNetworkAccess = host?.configuredNetworkAccess

  useEffect(() => {
    if (configuredNetworkAccess !== undefined) setAllowNetwork(configuredNetworkAccess)
  }, [configuredNetworkAccess])

  // Sign-in is refused over plain HTTP once this is on, so switching it on from an http page that
  // is not loopback locks the admin out of this very address after the restart.
  const onLoopback = isLoopback()
  const onPlainHttp = isPlainHttp()
  const turningOnHttps = onPlainHttp && draft?.requireHttps === true && saved?.requireHttps === false

  // Inside a container the port mapping decides who can reach Maki, so the switch only exists for
  // the desktop build and plain installs.
  const accessEditable = !!host && host.runtime !== 'docker' && allowNetwork !== null
  const accessDirty = accessEditable && allowNetwork !== host.configuredNetworkAccess
  const restartPending = !!host && host.configuredNetworkAccess !== host.networkAccess
  const waitsForRestart = restartPending && !accessDirty
  const port = host?.port ?? 8990

  const save = () => {
    if (dirty) commit()
    if (accessDirty && allowNetwork !== null) setNetworkAccess.mutate(allowNetwork)
  }

  return (
    <SettingsSection
      id="network"
      title={<Trans>Network</Trans>}
      icon={IconWorld}
      hint={t`Access, HTTPS and trusted proxies`}
      summary={
        <SettingsSummary query={hostQuery}>
          {() =>
            restartPending ? (
              <span className="settings-value" data-tone="warn">
                <Trans>Waits for a restart</Trans>
              </span>
            ) : host?.runtime === 'docker' ? (
              <Trans>Set by the container</Trans>
            ) : host?.networkAccess ? (
              <Trans>Reachable on port {port}</Trans>
            ) : (
              <Trans>This computer only</Trans>
            )
          }
        </SettingsSummary>
      }
      description={<Trans>Changes take effect after Maki restarts.</Trans>}
      dirty={dirty || accessDirty}
      unsaved={[
        accessDirty && t`Allow other devices on your network`,
        draft?.requireHttps !== saved?.requireHttps && t`Require HTTPS`,
        draft?.trustedProxies !== saved?.trustedProxies && t`Trusted proxies`,
      ].filter((name) => name !== false)}
      saving={saving || setNetworkAccess.isPending}
      saveError={saveError ?? setNetworkAccess.error}
      savedAt={Math.max(savedAt, setNetworkAccess.isSuccess ? setNetworkAccess.submittedAt : 0)}
      onDiscard={() => {
        discard()
        setNetworkAccess.reset()
        if (host) setAllowNetwork(host.configuredNetworkAccess)
      }}
      onSave={() => (turningOnHttps ? setConfirmingHttps(true) : save())}
      panelProps={{ p: 0 }}
    >
      {draft ? (
        <>
          <SettingsRows>
            {accessEditable && (
              <SettingRow
                label={t`Allow other devices on your network`}
                cue={waitsForRestart ? WAITS_FOR_RESTART : undefined}
                // The cue takes the hint's place, and here it stays until the restart: no gap kept for the hint.
                hint={
                  waitsForRestart
                    ? undefined
                    : host.runtime === 'desktop'
                      ? t`Phones and other computers can open Maki at this computer's address, port ${port}. If Windows blocked Maki once, allow it under Windows Security, Firewall, "Allow an app through firewall".`
                      : t`Phones and other computers can open Maki at this computer's address, port ${port}. Off means only this computer can.`
                }
                control={<Switch checked={allowNetwork} onChange={(e) => setAllowNetwork(e.currentTarget.checked)} />}
              />
            )}
            {accessEditable && !allowNetwork && host.configuredNetworkAccess && !onLoopback && (
              <NoteRow>
                <Note>
                  <Trans>
                    You are on this page from another device. After the restart, Maki only answers on the
                    computer it runs on.
                  </Trans>
                </Note>
              </NoteRow>
            )}
            {restartPending && (
              <NoteRow>
                <Note
                  action={
                    host.supervised && (
                      <Button
                        size="xs"
                        variant="default"
                        loading={restart.isPending}
                        onClick={() =>
                          restart.mutate(undefined, {
                            onSuccess: () =>
                              notifications.show({
                                message: now`Maki is restarting. This page reconnects when it is back.`,
                                color: 'var(--ok)',
                              }),
                          })
                        }
                      >
                        <Trans>Restart now</Trans>
                      </Button>
                    )
                  }
                >
                  <Trans>Network access changes after Maki restarts.</Trans>
                </Note>
              </NoteRow>
            )}
            <SettingRow
              label={t`Require HTTPS`}
              hint={t`Only turn this on once Maki is behind TLS.`}
              control={
                <Switch
                  checked={draft.requireHttps}
                  onChange={(e) => setDraft({ ...draft, requireHttps: e.currentTarget.checked })}
                />
              }
            />
            {onPlainHttp && draft.requireHttps && (
              <NoteRow>
                <Note tone="danger">
                  <Trans>
                    You are on this page over plain HTTP. After a restart, signing in at this address will be
                    refused. Open Maki through its HTTPS address first, or make sure you can reach it that way.
                  </Trans>
                </Note>
              </NoteRow>
            )}
          </SettingsRows>
          <SettingsRowsBlock>
            <TextInput
              label={t`Trusted proxies`}
              description={t`Comma-separated IPs or CIDR networks. Needed behind a reverse proxy.`}
              placeholder="172.18.0.0/16, 10.0.0.5"
              value={draft.trustedProxies}
              onChange={(e) => setDraft({ ...draft, trustedProxies: e.currentTarget.value })}
            />
          </SettingsRowsBlock>
        </>
      ) : (
        <SettingsRowsBlock>
          <SecurityCardWait bodyHeight={185} query={query} errorTitle={t`Couldn't load the network settings`} />
        </SettingsRowsBlock>
      )}

      <ConfirmDialog
        opened={confirmingHttps}
        onClose={() => setConfirmingHttps(false)}
        title={<Trans>Require HTTPS from a plain HTTP address?</Trans>}
        confirmLabel={<Trans>Save anyway</Trans>}
        loading={saving}
        onConfirm={() => {
          setConfirmingHttps(false)
          save()
        }}
      >
        <Trans>
          You are signed in over plain HTTP. Once Maki restarts it will refuse sign-in at this address,
          and getting back in needs a TLS proxy in front of Maki or an edit to the database.
        </Trans>
      </ConfirmDialog>
    </SettingsSection>
  )
}

/** A note between two rows, under the one it is about. */
function NoteRow({ children }: { children: ReactNode }) {
  return <div className="settings-row settings-rows-block">{children}</div>
}

function SsoGroup({ title, children }: { title: ReactNode; children: ReactNode }) {
  return (
    <Stack gap="md" className="sso-group">
      <SettingsGroupTitle>{title}</SettingsGroupTitle>
      {children}
    </Stack>
  )
}

/** Lowercases scheme and host and drops trailing slashes, the differences the server ignores. */
function normalizeAuthority(value: string) {
  const trimmed = value.trim()
  try {
    const url = new URL(trimmed)
    return url.origin + url.pathname.replace(/\/+$/, '')
  } catch {
    return trimmed.replace(/\/+$/, '')
  }
}

/**
 * Single sign-on. Admin-only, and a restart away from taking effect for the same reason the rest of
 * this file is: the OpenID Connect handler is built once and fetches the provider's discovery
 * document on first use.
 */
export function OidcSection() {
  const { t } = useLingui()
  const query = useOidcSettings()
  const { data } = query
  const save = useSaveOidcSettings()
  const [draft, setDraft] = useState<OidcSettings | null>(null)
  const [confirmingIssuer, setConfirmingIssuer] = useState(false)
  const [open, setOpen] = useState(false)

  useEffect(() => {
    if (data) setDraft(data)
  }, [data])

  if (!draft) {
    return (
      <SecurityCardShell
        id="oidc"
        title={<Trans>Single sign-on</Trans>}
        description={<Trans>Changes take effect after Maki restarts.</Trans>}
        bodyHeight={26}
        query={query}
        errorTitle={t`Couldn't load the single sign-on settings`}
      />
    )
  }

  const names: [keyof OidcSettings, string][] = [
    ['enabled', t`Enable single sign-on`],
    ['authority', t`Issuer URL`],
    ['clientId', t`Client ID`],
    ['clientSecret', t`Client secret`],
    ['displayName', t`Button label`],
    ['scopes', t`Scopes`],
    ['oidcOnly', t`Require single sign-on`],
    ['autoProvision', t`Create accounts on first sign-in`],
    ['usernameClaim', t`Username claim`],
    ['adminClaim', t`Admin claim`],
    ['permissionClaim', t`Permission claim`],
  ]
  const unsaved = data ? names.filter(([key]) => draft[key] !== data[key]).map(([, name]) => name) : []
  const mapsPermissions = Boolean(draft.adminClaim.trim() || draft.permissionClaim.trim())
  const redirectUrl = `${window.location.origin}${draft.redirectPath}`
  // Linked logins are keyed to the issuer, so any change beyond case and a trailing slash
  // unlinks them all.
  const issuerChanged =
    data !== undefined && data.authority.trim() !== '' && normalizeAuthority(draft.authority) !== normalizeAuthority(data.authority)
  const saveOidc = () => save.mutate(draft)

  return (
    <SettingsSection
      id="oidc"
      title={<Trans>Single sign-on</Trans>}
      description={<Trans>Changes take effect after Maki restarts.</Trans>}
      dirty={unsaved.length > 0}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        if (data) setDraft(data)
        save.reset()
      }}
      onSave={() => (issuerChanged ? setConfirmingIssuer(true) : saveOidc())}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingsRow
          title={<Trans>OpenID Connect provider</Trans>}
          status={draft.enabled ? { tone: 'ok', label: t`On` } : { tone: 'neutral', label: t`Off` }}
          summary={
            data?.authority.trim() ? (
              data.displayName.trim() || data.authority
            ) : (
              <Trans>Not set up.</Trans>
            )
          }
          opened={open}
          onToggle={() => setOpen((value) => !value)}
        >
          <Stack gap="md">
            <SsoGroup title={<Trans>Provider</Trans>}>
              <Stack gap={6}>
                <MonoValue value={redirectUrl} copy wrap />
                <Text size="xs" c="var(--ink-3)">
                  <Trans>Register this as the client&apos;s redirect URI.</Trans>
                </Text>
              </Stack>

              <Switch
                label={t`Enable single sign-on`}
                checked={draft.enabled}
                onChange={(e) => setDraft({ ...draft, enabled: e.currentTarget.checked })}
              />

              <TextInput
                label={t`Issuer URL`}
                description={t`Without /.well-known/openid-configuration.`}
                placeholder="https://auth.example.com"
                value={draft.authority}
                onChange={(e) => setDraft({ ...draft, authority: e.currentTarget.value })}
              />

              <div className="settings-field-grid" data-pairs>
                <TextInput
                  label={t`Client ID`}
                  autoComplete="off"
                  value={draft.clientId}
                  onChange={(e) => setDraft({ ...draft, clientId: e.currentTarget.value })}
                />
                <TextInput
                  label={t`Client secret`}
                  type="password"
                  autoComplete="new-password"
                  value={draft.clientSecret}
                  onChange={(e) => setDraft({ ...draft, clientSecret: e.currentTarget.value })}
                />
              </div>
            </SsoGroup>

            <SsoGroup title={<Trans>Sign-in behaviour</Trans>}>
              <div className="settings-field-grid" data-pairs>
                <TextInput
                  label={t`Button label`}
                  placeholder={t`Single sign-on`}
                  value={draft.displayName}
                  onChange={(e) => setDraft({ ...draft, displayName: e.currentTarget.value })}
                />
                <TextInput
                  label={t`Scopes`}
                  description={t`Space-separated. Keep email to match existing accounts.`}
                  placeholder="profile email"
                  value={draft.scopes}
                  onChange={(e) => setDraft({ ...draft, scopes: e.currentTarget.value })}
                />
              </div>

              <Switch
                label={t`Require single sign-on`}
                description={t`Administrators keep password sign-in.`}
                checked={draft.oidcOnly}
                onChange={(e) => setDraft({ ...draft, oidcOnly: e.currentTarget.checked })}
              />

              {draft.breakGlassActive && (
                <Note>
                  <Trans>
                    <Code>MAKI_ALLOW_LOCAL_LOGIN</Code> is set in this instance&apos;s environment, so password
                    sign-in is available to every account regardless of the switch above. Remove the variable
                    and restart to enforce it again.
                  </Trans>
                </Note>
              )}

              <Switch
                label={t`Create accounts on first sign-in`}
                description={t`Anyone your provider signs in gets an account, with no library access.`}
                checked={draft.autoProvision}
                onChange={(e) => setDraft({ ...draft, autoProvision: e.currentTarget.checked })}
              />
            </SsoGroup>

            <SsoGroup title={<Trans>Claims</Trans>}>
              <TextInput
                label={t`Username claim`}
                description={t`Used when creating an account.`}
                placeholder="preferred_username"
                value={draft.usernameClaim}
                onChange={(e) => setDraft({ ...draft, usernameClaim: e.currentTarget.value })}
              />

              <div className="settings-field-grid" data-pairs>
                <TextInput
                  label={t`Admin claim`}
                  description={<Trans>Written <Code>claim=value</Code>, e.g. <Code>groups=maki-admins</Code>.</Trans>}
                  placeholder="groups=maki-admins"
                  value={draft.adminClaim}
                  onChange={(e) => setDraft({ ...draft, adminClaim: e.currentTarget.value })}
                />
                <TextInput
                  label={t`Permission claim`}
                  description={<Trans>Values name permissions, e.g. <Code>DownloadChapters</Code>.</Trans>}
                  placeholder="groups"
                  value={draft.permissionClaim}
                  onChange={(e) => setDraft({ ...draft, permissionClaim: e.currentTarget.value })}
                />
              </div>

              {mapsPermissions && (
                <Note tone="info">
                  <Trans>
                    With either claim set, your provider is the authority on permissions: they are recomputed
                    on every sign-in, so changes made on the Users page are overwritten the next time that
                    person signs in. Leave both empty to keep permissions here.
                  </Trans>
                </Note>
              )}
            </SsoGroup>
          </Stack>
        </SettingsRow>
      </SettingsRows>

      <ConfirmDialog
        opened={confirmingIssuer}
        onClose={() => setConfirmingIssuer(false)}
        title={<Trans>Change the issuer URL?</Trans>}
        confirmLabel={<Trans>Save anyway</Trans>}
        loading={save.isPending}
        onConfirm={() => {
          setConfirmingIssuer(false)
          saveOidc()
        }}
      >
        <Trans>
          Single sign-on logins are tied to the issuer. After a restart, people who signed in through
          the old one are matched again by their verified email where they have one, and otherwise
          have to link single sign-on again.
        </Trans>
      </ConfirmDialog>
    </SettingsSection>
  )
}
