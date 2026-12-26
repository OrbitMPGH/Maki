import { useEffect, type ReactNode } from 'react'
import { Button, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import type { RootFolder } from '../../api/types'
import { formatBytes } from '../../format'
import { IconFolder, IconPencil, IconTrash } from '../../lib/icons'
import type { useDrillPages } from '../ui/DrillPanel'
import type { ListQuery } from '../ui/ListState'
import { MonoValue } from '../ui/MonoValue'
import { ProgressBar } from '../ui/ProgressBar'
import { NewSettingPill } from './NewSettingPill'
import { RootFolderMinFreeInput } from './RootFolderMinFreeInput'
import { isLow, keptFree } from './rootFolderSpace'
import { SettingRow } from './SettingRow'
import { SettingsRows, SettingsRowsBlock, SettingsRowsState } from './SettingsRow'
import { SettingsRowsDrill, SettingsRowsDrillPage } from './SettingsRowsDrill'

export type RootFolderPage = 'main' | 'folder' | 'add'

/**
 * The root folders as rows of the Folders section: how much room each has left, and a page for each with
 * what can be done to it. Adding one is a page too, and stands here while there is no folder yet.
 */
export function RootFolderRows({
  query,
  folders,
  pages,
  openId,
  onOpen,
  addForm,
  adding,
  onEdit,
  onRemove,
}: {
  query: ListQuery
  folders: RootFolder[]
  pages: ReturnType<typeof useDrillPages<RootFolderPage>>
  /** The folder whose page is open, or was last. */
  openId: number | null
  onOpen: (id: number) => void
  addForm: ReactNode
  /** Something is typed in it: a link to the root folders then goes there. */
  adding: boolean
  onEdit: (folder: RootFolder) => void
  onRemove: (folder: RootFolder) => void
}) {
  const { t } = useLingui()
  const { page, reset } = pages
  const folder = folders.find((f) => f.id === openId)
  const gone = page === 'folder' && !folder
  useEffect(() => {
    if (gone) reset()
    // Only when it goes: `reset` is a new function on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [gone])
  const only = folders.length === 1 ? folders[0] : undefined

  return (
    <SettingsRowsState query={query} errorTitle={t`Couldn't load the root folders`} rows={1}>
      {folders.length === 0 ? (
        addForm
      ) : (
        <SettingsRowsDrill
          page={page}
          depth={pages.depth}
          onTarget={pages.reset}
          // Every folder has the setting, so a link opens a page only where there is no choice.
          targetPages={{ ...(only && { 'low-disk-hold': 'folder' }), ...(adding && { 'root-folders': 'add' }) }}
          onTargetPage={(to) => {
            if (to === 'folder' && only) onOpen(only.id)
            pages.open(to)
          }}
        >
          {page === 'main' && (
            <SettingsRows>
              {folders.map((f) => (
                <SettingRow
                  key={f.id}
                  ref={f.id === openId ? pages.rowRef('folder') : undefined}
                  icon={IconFolder}
                  label={
                    <>
                      <FolderPath path={f.path} />
                      <NewSettingPill id="low-disk-hold" />
                    </>
                  }
                  value={<FolderSpace folder={f} />}
                  below={<FolderSpaceBar folder={f} />}
                  onOpen={() => {
                    onOpen(f.id)
                    pages.open('folder')
                  }}
                />
              ))}
            </SettingsRows>
          )}
          {page === 'folder' && folder && (
            <SettingsRowsDrillPage
              title={<FolderPath path={folder.path} />}
              backRef={pages.backRef}
              onBack={pages.back}
            >
              <SettingsRows>
                <SettingRow
                  label={t`Path`}
                  hint={<MonoValue value={folder.path} copy wrap />}
                  control={() => (
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={<IconPencil size={16} />}
                      aria-label={t`Edit root folder`}
                      onClick={() => onEdit(folder)}
                    >
                      <Trans>Edit</Trans>
                    </Button>
                  )}
                />
                <SettingRow
                  settingId="low-disk-hold"
                  label={t`Free space to keep`}
                  hint={t`Downloads into the folder wait while its drive has less free space than this, and carry on by themselves once there is room. 0 never waits.`}
                  control={(control) => <RootFolderMinFreeInput key={folder.id} folder={folder} control={control} />}
                />
              </SettingsRows>
              <SettingsRowsBlock>
                <Button
                  size="xs"
                  variant="subtle"
                  color="var(--danger)"
                  leftSection={<IconTrash size={16} />}
                  onClick={() => onRemove(folder)}
                >
                  <Trans>Remove folder</Trans>
                </Button>
              </SettingsRowsBlock>
            </SettingsRowsDrillPage>
          )}
          {page === 'add' && (
            <SettingsRowsDrillPage
              title={<Trans>Add folder</Trans>}
              backRef={pages.backRef}
              onBack={pages.back}
              settingId="root-folders"
            >
              {addForm}
            </SettingsRowsDrillPage>
          )}
        </SettingsRowsDrill>
      )}
    </SettingsRowsState>
  )
}

/** Cut in its middle on a narrow row, and read out whole: the two halves would be two words. */
function FolderPath({ path }: { path: string }) {
  return (
    <>
      <VisuallyHidden>{path}</VisuallyHidden>
      <span aria-hidden className="root-folder-path">
        <MonoValue value={path} focusable={false} />
      </span>
    </>
  )
}

function FolderSpace({ folder }: { folder: RootFolder }) {
  if (!folder.accessible) {
    return (
      <span className="settings-value" data-tone="danger">
        <Trans>Can't be reached</Trans>
      </span>
    )
  }
  if (folder.freeSpace === null) return <Trans>Free space not known</Trans>
  const free = formatBytes(folder.freeSpace)
  const kept = formatBytes(keptFree(folder))
  return (
    <span className="settings-value" data-tone={isLow(folder) ? 'warn' : undefined}>
      {keptFree(folder) > 0 ? (
        <Trans>
          {free} free, {kept} kept free
        </Trans>
      ) : (
        <Trans>{free} free</Trans>
      )}
    </span>
  )
}

/** What is used from the start, what is kept free at the end. The row's value says the same in words. */
function FolderSpaceBar({ folder }: { folder: RootFolder }) {
  const { accessible, freeSpace, totalSpace } = folder
  if (!accessible) return <ProgressBar kind="share" tone="danger" value={1} max={1} />
  if (freeSpace === null || !totalSpace) return null
  const kept = Math.min(1, keptFree(folder) / totalSpace)
  return (
    <div className="root-folder-space">
      <ProgressBar kind="share" tone={isLow(folder) ? 'warn' : undefined} value={totalSpace - freeSpace} max={totalSpace} />
      {kept > 0 && <span className="root-folder-kept" style={{ width: `${kept * 100}%` }} />}
    </div>
  )
}
