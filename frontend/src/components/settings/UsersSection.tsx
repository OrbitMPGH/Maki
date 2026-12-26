import '../../styles/settings.css'
import '../../styles/users-section.css'
import { type FormEvent, type ReactNode, useMemo, useState } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { useKeptValue } from '../../lib/useKeptValue'
import {
  ActionIcon,
  Button,
  Checkbox,
  Group,
  Input,
  MultiSelect,
  PasswordInput,
  SegmentedControl,
  SimpleGrid,
  Skeleton,
  Stack,
  Switch,
  Table,
  Text,
  TextInput,
  VisuallyHidden,
} from '@mantine/core'
import { notifications } from '../../lib/toast'
import {
  IconBan,
  IconDownload,
  IconLibrary,
  IconBook,
  IconPencil,
  IconPlus,
  IconShield,
  IconTrash,
} from '../../lib/icons'
import {
  useCreateUser,
  useDeleteUser,
  useResetUserTwoFactor,
  useSetUserMode,
  useUnlinkUserOidc,
  useUpdateUser,
  useUserMode,
  useLoginNames,
  useSetLoginNames,
  useUsers,
  type Permission,
  type SaveUserBody,
  type UserSummary,
} from '../../api/auth'
import { CONTENT_RATINGS, CONTENT_RATING_LABELS, useRootFolders } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { useLingui } from '@lingui/react'
import { Trans, Plural, useLingui as useLinguiMacro } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Modal } from '../ui/Modal'
import { ModalFooter, ModalHeading, ModalNote } from '../ui/ModalShell'
import { contentRatingVisual } from '../ui/status'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { SettingRow } from './SettingRow'
import { SettingsRows } from './SettingsRow'
import { useInstantSave } from './useInstantSave'
import { TimeAgo } from '../ui/TimeAgo'
import { MODAL_SIZE } from '../ui/modalSizes'
import { LightBadge } from '../series/lightMantine'
import { EmptyState } from '../ui/EmptyState'
import { ListError, listState } from '../ui/ListState'

/**
 * Grantable permissions, in the order they read best. `Admin` is deliberately not in this list: it is
 * a separate switch, because it implies every other one and mixing it into the same checkbox group
 * makes that invisible.
 *
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string here
 * would be stuck in whichever language was active at that moment. `useGrantablePermissions` renders
 * them at the call site.
 */
type PermissionGroup = 'library' | 'downloads' | 'sharing'

const GRANTABLE_DEFS: {
  value: Exclude<Permission, 'Admin'>
  group: PermissionGroup
  label: MessageDescriptor
  hint?: MessageDescriptor
}[] = [
  { value: 'AddSeries', group: 'library', label: msg`Add series` },
  { value: 'DeleteSeries', group: 'library', label: msg`Delete series` },
  { value: 'DownloadChapters', group: 'downloads', label: msg`Download chapters` },
  { value: 'ManageDownloadQueue', group: 'downloads', label: msg`Manage queue` },
  { value: 'ManageSources', group: 'downloads', label: msg`Manage sources` },
  {
    value: 'EditMetadata',
    group: 'library',
    label: msg`Edit metadata`,
    hint: msg`Refresh metadata, rewrite ComicInfo, change monitoring`,
  },
  { value: 'ManageTags', group: 'library', label: msg`Manage tags` },
  { value: 'ChangeContentRating', group: 'sharing', label: msg`Change own content rating` },
  { value: 'UseTrackers', group: 'sharing', label: msg`Use trackers` },
  { value: 'UseOpds', group: 'sharing', label: msg`Use OPDS` },
  { value: 'ImportLibrary', group: 'library', label: msg`Import library` },
  { value: 'ArchiveSeries', group: 'library', label: msg({ message: 'Archive series', context: 'series' }) },
]

function useGrantablePermissions() {
  const { _, i18n } = useLingui()
  return useMemo(
    () => GRANTABLE_DEFS.map((g) => ({ value: g.value, group: g.group, label: _(g.label), hint: g.hint && _(g.hint) })),
    [_, i18n.locale],
  )
}

/** Mirrors MakiPermission's bit positions. Values are persisted, so this order is part of the schema. */
const BIT: Record<Permission, number> = {
  Admin: 1 << 0,
  AddSeries: 1 << 1,
  DeleteSeries: 1 << 2,
  DownloadChapters: 1 << 3,
  ManageDownloadQueue: 1 << 4,
  ManageSources: 1 << 5,
  EditMetadata: 1 << 6,
  ManageTags: 1 << 7,
  ChangeContentRating: 1 << 8,
  UseTrackers: 1 << 9,
  UseOpds: 1 << 10,
  ImportLibrary: 1 << 11,
  ArchiveSeries: 1 << 12,
}

/**
 * Single-user mode hides Requests, the Stats reader picker and the leaderboard. Kept beside the user
 * list so whoever is about to add a second account sees that those exist, and that adding one turns
 * them back on.
 */
function UserModeRow({ users }: { users: UserSummary[] | undefined }) {
  const { t } = useLinguiMacro()
  const { data: mode } = useUserMode()
  const { mutateAsync } = useSetUserMode()
  const { value: checked, change, cue } = useInstantSave({
    value: mode?.singleUser ?? false,
    save: (singleUser) => mutateAsync(singleUser),
  })

  const disabled = (users ?? []).filter((u) => u.disabled)
  const disabledName = disabled[0]?.displayName?.trim() || disabled[0]?.userName
  // The mode is on beside accounts in the list below only because those cannot sign in.
  const disabledNote =
    !checked || disabled.length === 0
      ? null
      : disabled.length === 1
        ? t`${disabledName} is disabled.`
        : plural(disabled.length, { one: '# account is disabled.', other: '# accounts are disabled.' })

  return (
    <SettingRow
      settingId="user-mode"
      label={t`Single-user mode`}
      hint={[t`Hides the controls for sharing the instance.`, disabledNote].filter(Boolean).join(' ')}
      disabled={
        mode?.available === false
          ? t`Multi-user mode is on because more than one account is enabled. Disable or delete the others to switch back.`
          : !mode
      }
      cue={cue}
      control={<Switch checked={checked} onChange={(e) => change(e.currentTarget.checked)} />}
    />
  )
}

/**
 * Login names are hidden from everyone but admins and their owner, since one is half of a password
 * login. A household that knows each other can show them instead of "Another reader".
 */
function LoginNamesRow() {
  const { t } = useLinguiMacro()
  const { data: setting } = useLoginNames()
  const { mutateAsync } = useSetLoginNames()
  const { value: checked, change, cue } = useInstantSave({
    value: setting?.visible ?? false,
    save: (visible) => mutateAsync(visible),
  })

  return (
    <SettingRow
      settingId="login-names"
      label={t`Show login names to everyone`}
      hint={t`Readers without a display name appear under their login name on shared notes, the leaderboard and edit history, instead of "Another reader". Anyone who can sign in then sees every username.`}
      disabled={!setting}
      cue={cue}
      control={<Switch checked={checked} onChange={(e) => change(e.currentTarget.checked)} />}
    />
  )
}

export function UsersSection() {
  const { t } = useLinguiMacro()
  const renderLabel = useLabel()
  const usersQuery = useUsers()
  const users = usersQuery.data
  const phase = listState(usersQuery)
  const { me, singleUser } = useAuth()
  const [editing, setEditing] = useState<UserSummary | 'new' | null>(null)
  const shownEditing = useKeptValue(editing)
  const [deleting, setDeleting] = useState<UserSummary | null>(null)
  const remove = useDeleteUser()
  const deletingName = deleting ? deleting.displayName?.trim() || deleting.userName : ''

  const accountCount = users?.length

  return (
    <SettingsSection
      id="users"
      title={<Trans>Users</Trans>}
      actions={
        <>
          {accountCount !== undefined && (
            <span className="users-count">
              <Plural value={accountCount} one="# account" other="# accounts" />
            </span>
          )}
          <Button size="xs" variant="light" leftSection={<IconPlus size={16} />} onClick={() => setEditing('new')}>
            <Trans>Add user</Trans>
          </Button>
        </>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <UserModeRow users={users} />
        {!singleUser && <LoginNamesRow />}
      </SettingsRows>

      {phase === 'offline' ? (
        <div className="users-accounts users-load-error">
          <EmptyState compact title={t`Not available offline`} />
        </div>
      ) : phase === 'error' ? (
        <div className="users-accounts users-load-error">
          <ListError title={t`Couldn't load the accounts`} error={usersQuery.error} onRetry={usersQuery.refetch} />
        </div>
      ) : (
        <Table.ScrollContainer minWidth={576} className="users-accounts">
          <Table className="panel-table ops-table users-table table-stack">
            <Table.Thead>
              <Table.Tr>
                <Table.Th><Trans>User</Trans></Table.Th>
                <Table.Th><Trans>Permissions</Trans></Table.Th>
                <Table.Th><Trans>Rating</Trans></Table.Th>
                <Table.Th><Trans>Last sign-in</Trans></Table.Th>
                <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody className={phase === 'pending' ? 'delayed-fallback' : undefined} aria-busy={phase === 'pending' || undefined}>
              {phase === 'pending' &&
                Array.from({ length: 3 }, (_, r) => (
                  <Table.Tr key={r} aria-hidden>
                    <Table.Td data-stack="lead">
                      <Group gap={10} wrap="nowrap">
                        <Skeleton circle h={28} w={28} />
                        <Skeleton h={10} w={r === 1 ? 72 : 104} />
                      </Group>
                    </Table.Td>
                    <Table.Td><Skeleton h={10} w={88} /></Table.Td>
                    <Table.Td><Skeleton h={10} w={40} /></Table.Td>
                    <Table.Td><Skeleton h={10} w={64} /></Table.Td>
                    <Table.Td data-stack="end" />
                  </Table.Tr>
                ))}
              {users?.map((user) => {
                const granted = user.permissionNames.length
                const name = user.displayName?.trim() || user.userName
                const rating = contentRatingVisual(user.maxContentRating)
                return (
                  <Table.Tr key={user.id} data-muted={user.disabled || undefined}>
                    <Table.Td data-stack="lead">
                      <Group gap={10} wrap="nowrap">
                        <span className="user-avatar" aria-hidden>
                          {name.charAt(0).toUpperCase()}
                        </span>
                        <Text fz="sm" fw={600} c="var(--ink-hi)">{name}</Text>
                        {user.id === me?.id && (
                          <LightBadge color="var(--brand)">
                            <Trans>You</Trans>
                          </LightBadge>
                        )}
                        {user.disabled && (
                          <LightBadge color="var(--neutral)" leftSection={<IconBan size={12} aria-hidden />}>
                            <Trans>Disabled</Trans>
                          </LightBadge>
                        )}
                      </Group>
                    </Table.Td>
                    <Table.Td>
                      {user.isAdmin ? (
                        <LightBadge color="var(--brand)" leftSection={<IconShield size={12} />}>
                          <Trans>Administrator</Trans>
                        </LightBadge>
                      ) : (
                        <LightBadge color="var(--neutral)">
                          <Plural value={granted} one="# permission" other="# permissions" />
                        </LightBadge>
                      )}
                    </Table.Td>
                    <Table.Td>
                      {rating ? (
                        <LightBadge color={rating.color} leftSection={<rating.Icon size={12} />}>
                          {renderLabel(rating.label)}
                        </LightBadge>
                      ) : (
                        <Text fz="xs" c="var(--ink-3)">
                          {renderLabel(CONTENT_RATING_LABELS[user.maxContentRating] ?? user.maxContentRating)}
                        </Text>
                      )}
                    </Table.Td>
                    <Table.Td c="var(--ink-3)" data-label={t`Last sign-in`}>
                      {user.lastLoginAt ? <TimeAgo value={user.lastLoginAt} /> : <Trans>Never</Trans>}
                    </Table.Td>
                    <Table.Td ta="right" data-stack="end">
                      <Group gap={2} justify="flex-end" wrap="nowrap">
                        <ActionIcon
                          variant="subtle"
                          color="var(--neutral)"
                          data-row-action
                          aria-label={t`Edit ${name}`}
                          onClick={() => setEditing(user)}
                        >
                          <IconPencil size={16} />
                        </ActionIcon>
                        {/* Hidden for your own row: the server refuses it anyway, so offering it would
                            only produce an error message. An invisible one keeps Edit in its column. */}
                        {user.id !== me?.id ? (
                          <ActionIcon
                            variant="subtle"
                            color="var(--danger)"
                            data-row-action="danger"
                            aria-label={t`Delete ${name}`}
                            onClick={() => setDeleting(user)}
                          >
                            <IconTrash size={16} />
                          </ActionIcon>
                        ) : (
                          <ActionIcon variant="subtle" aria-hidden tabIndex={-1} style={{ visibility: 'hidden' }}>
                            <IconTrash size={16} />
                          </ActionIcon>
                        )}
                      </Group>
                    </Table.Td>
                  </Table.Tr>
                )
              })}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      <LazyOverlay open={editing != null}>
        {(committed, onExited) =>
          shownEditing && (
            <UserModal
              key={shownEditing === 'new' ? 'new' : shownEditing.id}
              target={shownEditing}
              opened={committed && editing != null}
              onExited={onExited}
              onClose={() => setEditing(null)}
            />
          )
        }
      </LazyOverlay>

      <ConfirmDialog
        opened={deleting !== null}
        onClose={() => setDeleting(null)}
        title={<Trans>Delete {deletingName}?</Trans>}
        confirmLabel={<Trans>Delete user</Trans>}
        loading={remove.isPending}
        onConfirm={() =>
          deleting &&
          remove.mutate(deleting.id, {
            onSuccess: () => setDeleting(null),
          })
        }
        items={[
          {
            effect: 'goes',
            label: <Trans>Their account, reading progress, bookmarks and ratings</Trans>,
            note: <Trans>This can't be undone.</Trans>,
          },
          { effect: 'goes', label: <Trans>Their notes and replies</Trans> },
          {
            effect: 'stays',
            label: <Trans>Shared notes others replied to</Trans>,
            note: <Trans>The text is cleared, the replies stay.</Trans>,
          },
        ]}
      />
    </SettingsSection>
  )
}

function UserModal({
  target,
  opened,
  onExited,
  onClose,
}: {
  target: UserSummary | 'new'
  opened: boolean
  onExited: () => void
  onClose: () => void
}) {
  const { t } = useLinguiMacro()
  const renderLabel = useLabel()
  const grantable = useGrantablePermissions()
  const isNew = target === 'new'
  const { data: users } = useUsers()
  // Read from the list rather than the row that opened the modal, so a reset shows up here.
  const existing = target === 'new' ? null : (users?.find((u) => u.id === target.id) ?? target)
  const { me } = useAuth()
  const { data: rootFolders } = useRootFolders()
  const create = useCreateUser()
  const update = useUpdateUser()
  const resetTwoFactor = useResetUserTwoFactor()
  const unlinkOidc = useUnlinkUserOidc()
  const [confirming, setConfirming] = useState<'twoFactor' | 'sso' | null>(null)

  const [username, setUsername] = useState(existing?.userName ?? '')
  const [displayName, setDisplayName] = useState(existing?.displayName ?? '')
  const [password, setPassword] = useState('')
  const [isAdmin, setIsAdmin] = useState(existing?.isAdmin ?? false)
  const [granted, setGranted] = useState<Set<string>>(
    new Set(existing?.permissionNames.filter((p) => p !== 'Admin') ?? ['UseOpds', 'UseTrackers']),
  )
  const [rating, setRating] = useState(existing?.maxContentRating ?? 'safe')
  const [allRootFolders, setAllRootFolders] = useState(existing?.allRootFolders ?? false)
  const [folderIds, setFolderIds] = useState<string[]>(
    existing?.rootFolderIds.map(String) ?? [],
  )
  const [disabled, setDisabled] = useState(existing?.disabled ?? false)

  const work = JSON.stringify([username, displayName, password, isAdmin, [...granted].sort(), rating, allRootFolders, folderIds, disabled])
  const [startedAs] = useState(work)

  const editingSelf = existing?.id === me?.id
  const busy = create.isPending || update.isPending

  function permissionsValue(): number {
    if (isAdmin) return BIT.Admin
    let value = 0
    for (const name of granted) value |= BIT[name as Permission] ?? 0
    return value
  }

  function submit() {
    const body: SaveUserBody = {
      username: username.trim(),
      // An empty string clears the name on edit; leaving it out would keep the old one.
      displayName: isNew ? displayName.trim() || undefined : displayName.trim(),
      permissions: permissionsValue(),
      maxContentRating: rating,
      allRootFolders,
      // Left out while every folder is granted so unticking later restores the earlier selection.
      rootFolderIds: allRootFolders ? undefined : folderIds.map(Number),
      disabled,
    }
    if (password) body.password = password

    const onSuccess = () => {
      notifications.show({ message: isNew ? now`User created` : now`User updated`, color: 'var(--ok)' })
      onClose()
    }

    if (isNew) {
      create.mutate(body, { onSuccess })
    } else {
      update.mutate({ id: existing!.id, ...body }, { onSuccess })
    }
  }

  const editName = existing?.userName

  const grantedCount = granted.size
  const permissionGroups: { key: PermissionGroup; label: ReactNode; icon: ReactNode }[] = [
    { key: 'library', label: <Trans>Library</Trans>, icon: <IconLibrary size={16} /> },
    { key: 'downloads', label: <Trans>Downloads</Trans>, icon: <IconDownload size={16} /> },
    { key: 'sharing', label: <Trans>Reading and sharing</Trans>, icon: <IconBook size={16} /> },
  ]
  const cannotSubmit = !username.trim() || (isNew && password.length < 10)

  return (
    <Modal
      opened={opened}
      onExitTransitionEnd={onExited}
      onClose={onClose}
      closeOnEscape={!confirming}
      closeOnClickOutside={!confirming}
      dirty={work !== startedAs}
      title={
        <ModalHeading
          title={isNew ? t`Add user` : t`Edit ${editName}`}
        />
      }
      size={MODAL_SIZE.default}
    >
      <Stack
        component="form"
        gap="md"
        onSubmit={(e: FormEvent) => {
          e.preventDefault()
          if (cannotSubmit) return
          submit()
        }}
      >
        <SimpleGrid cols={{ base: 1, xs: 2 }}>
          <TextInput
            label={t`Username`}
            autoComplete="off"
            required
            value={username}
            onChange={(e) => setUsername(e.currentTarget.value)}
          />
          <TextInput
            label={t`Display name`}
            value={displayName}
            onChange={(e) => setDisplayName(e.currentTarget.value)}
          />
        </SimpleGrid>
        <PasswordInput
          label={isNew ? t`Password` : t`New password`}
          description={isNew ? t`At least 10 characters` : t`Leave blank to keep the current one`}
          autoComplete="new-password"
          required={isNew}
          value={password}
          onChange={(e) => setPassword(e.currentTarget.value)}
        />

        <div className="user-form-group">
          <div className="user-form-title">
            <Trans>Admin</Trans>
          </div>
          <Switch
            label={t`Administrator`}
            description={t`Grants every permission and the Settings pages.`}
            checked={isAdmin}
            // An admin cannot demote themselves: the server refuses it, since the last admin standing
            // could otherwise lock the instance out of its own settings.
            disabled={editingSelf && existing?.isAdmin}
            onChange={(e) => setIsAdmin(e.currentTarget.checked)}
          />
          {editingSelf && existing?.isAdmin && (
            <ModalNote tone="info">
              <Trans>
                You cannot remove your own administrator permission. Promote another account first, then
                edit this one from there.
              </Trans>
            </ModalNote>
          )}
        </div>

        {!isAdmin && (
          <div className="user-form-group">
            <div className="user-form-title">
              <Trans>Permissions</Trans>
            </div>
            <SimpleGrid cols={{ base: 1, xs: 2 }} spacing="lg" verticalSpacing="md">
              {permissionGroups.map((group) => (
                <Stack key={group.key} gap={6} className="user-permission-group">
                  <div className="user-form-heading">
                    {group.icon}
                    {group.label}
                  </div>
                  {grantable
                    .filter((permission) => permission.group === group.key)
                    .map((permission) => (
                      <Checkbox
                        key={permission.value}
                        label={permission.label}
                        description={permission.hint}
                        checked={granted.has(permission.value)}
                        onChange={(e) => {
                          const next = new Set(granted)
                          if (e.currentTarget.checked) next.add(permission.value)
                          else next.delete(permission.value)
                          setGranted(next)
                        }}
                      />
                    ))}
                </Stack>
              ))}
            </SimpleGrid>
          </div>
        )}

        <div className="user-form-group">
          <div className="user-form-title">
            <Trans>Library access</Trans>
          </div>
          <Input.Wrapper label={t`Maximum content rating`}>
            <SegmentedControl
              fullWidth
              mt={4}
              aria-label={t`Maximum content rating`}
              data={CONTENT_RATINGS.map((r) => ({ value: r, label: renderLabel(CONTENT_RATING_LABELS[r]) }))}
              value={rating}
              onChange={setRating}
            />
          </Input.Wrapper>
          <Switch
            label={t`Access all root folders`}
            description={t`Including root folders added later.`}
            checked={allRootFolders}
            onChange={(e) => setAllRootFolders(e.currentTarget.checked)}
          />
          {!allRootFolders && (
            <MultiSelect
              label={t`Root folders`}
              description={t`None selected means an empty library.`}
              data={rootFolders?.map((f) => ({ value: String(f.id), label: f.path })) ?? []}
              value={folderIds}
              onChange={setFolderIds}
            />
          )}
        </div>

        {(!isNew || (existing && !editingSelf && (existing.twoFactorEnabled || existing.oidcLinked))) && (
          <div className="user-form-group">
            <div className="user-form-title">
              <Trans>Account</Trans>
            </div>
            {!isNew && (
              <Switch
                label={t`Disabled`}
                description={t`Blocks sign-in. Keeps the account and its history.`}
                checked={disabled}
                disabled={editingSelf}
                onChange={(e) => setDisabled(e.currentTarget.checked)}
              />
            )}
            {existing && !editingSelf && (existing.twoFactorEnabled || existing.oidcLinked) && (
              <Group gap="xs">
                {existing.twoFactorEnabled && (
                  <Button size="xs" variant="light" color="var(--danger)" onClick={() => setConfirming('twoFactor')}>
                    <Trans>Reset two-factor</Trans>
                  </Button>
                )}
                {existing.oidcLinked && (
                  <Button size="xs" variant="light" color="var(--danger)" onClick={() => setConfirming('sso')}>
                    <Trans>Remove single sign-on</Trans>
                  </Button>
                )}
              </Group>
            )}
          </div>
        )}

        <ModalFooter
          status={
            isAdmin ? (
              <Trans>Administrator, every permission</Trans>
            ) : (
              <Plural value={grantedCount} one="# permission" other="# permissions" />
            )
          }
        >
          <Button variant="default" onClick={onClose}>
            <Trans>Cancel</Trans>
          </Button>
          <Button type="submit" loading={busy} disabled={cannotSubmit}>
            {isNew ? <Trans>Create</Trans> : <Trans>Save</Trans>}
          </Button>
        </ModalFooter>
      </Stack>

      <ConfirmDialog
        opened={confirming === 'twoFactor'}
        onClose={() => setConfirming(null)}
        title={<Trans>Reset two-factor for {editName}?</Trans>}
        confirmLabel={<Trans>Reset two-factor</Trans>}
        loading={resetTwoFactor.isPending}
        onConfirm={() =>
          existing &&
          resetTwoFactor.mutate(existing.id, {
            onSuccess: () => {
              setConfirming(null)
              notifications.show({ message: now`Two-factor turned off for this account`, color: 'var(--ok)' })
            },
          })
        }
      >
        <Trans>
          Their second factor is turned off and the authenticator reset, so a password is all that
          protects the account until they set it up again.
        </Trans>
      </ConfirmDialog>

      <ConfirmDialog
        opened={confirming === 'sso'}
        onClose={() => setConfirming(null)}
        title={<Trans>Remove single sign-on for {editName}?</Trans>}
        confirmLabel={<Trans>Remove single sign-on</Trans>}
        loading={unlinkOidc.isPending}
        onConfirm={() =>
          existing &&
          unlinkOidc.mutate(existing.id, {
            onSuccess: () => {
              setConfirming(null)
              notifications.show({ message: now`Single sign-on removed from this account`, color: 'var(--ok)' })
            },
          })
        }
      >
        <Trans>They will have to link single sign-on again, or use a password, to sign in.</Trans>
      </ConfirmDialog>
    </Modal>
  )
}
