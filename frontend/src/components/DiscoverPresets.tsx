import { errorText } from '../api/errorText'
import { useEffect, useRef, useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { ActionIcon, Button, Group, Menu, Text, TextInput } from '@mantine/core'
import { notifications, errToast, okToast } from '../lib/toast'
import { IconBookmark, IconDeviceFloppy, IconEyeOff, IconLayoutRows, IconTrash } from '../lib/icons'
import {
  useCreateDiscoverPreset, useDeleteDiscoverPreset, useDiscoverPresets, type DiscoverPreset, useHiddenContent, useSaveHiddenContent,
  type CatalogueTerm, type RecommendationFilters,
} from '../api/hooks'
import type { CustomRailSpec } from '../api/customRails'
import { filtersFromSpec } from './CatalogueFilters'
import { TermPicker } from './CatalogueRules'
import { ModalFooter } from './ui/ModalShell'
import { CustomRailEditor } from './rails/CustomRailEditor'
import { MODAL_SIZE } from './ui/modalSizes'
import { Tooltip } from './ui/Tooltip'
import { FormModal } from './FormModal'

export function PresetMenu({ current, onLoad, railDraft, compact = false }:   {
  current: () => RecommendationFilters; onLoad: (filters: RecommendationFilters) => void; railDraft?: () => CustomRailSpec; compact?: boolean;
}) {
  const { t } = useLingui()
  const { data: presets } = useDiscoverPresets()
  const remove = useDeleteDiscoverPreset()
  const restore = useCreateDiscoverPreset()
  const [saveOpen, setSaveOpen] = useState(false)
  const [railSpec, setRailSpec] = useState<CustomRailSpec | null>(null)
  const removePreset = (preset: DiscoverPreset) => {
    const name = preset.name
    remove.mutate(preset.id, {
      onSuccess: () => {
        const toastId = notifications.show({
          autoClose: 8000,
          withAction: true,
          message: (
            <Group gap="xs" wrap="nowrap" justify="space-between">
              <Text size="sm"><Trans>Deleted saved filter {name}.</Trans></Text>
              <Button
                size="xs" variant="subtle" style={{ flexShrink: 0 }}
                onClick={() => {
                  notifications.hide(toastId)
                  restore.mutate(
                    { name: preset.name, spec: preset.spec },
                    {
                      onError: (err) => { const detail = errorText(err); errToast(now`Failed to restore filter: ${detail}`) },
                    },
                  )
                }}
              >
                <Trans>Undo</Trans>
              </Button>
            </Group>
          ),
        })
      },
    })
  }
  return (
    <>
      <Menu position="bottom-start" withinPortal shadow="md" width={280}>
        <Menu.Target>
          {compact ? (<Tooltip label={t`Saved filters`}><ActionIcon variant="default" size="input-xs" aria-label={t`Saved filters`}><IconBookmark size={16} /></ActionIcon></Tooltip>) : (<Button size="xs" variant="default" leftSection={<IconBookmark size={16} />}><Trans>Saved filters</Trans></Button>)}
        </Menu.Target>
        <Menu.Dropdown>
          {(presets ?? []).length === 0 && (<Text size="xs" c="var(--ink-3)" px="sm" py={6}><Trans>Nothing saved yet.</Trans></Text>)}
          {(presets ?? []).map((preset) => {
            const presetName = preset.name
            return (
            <Group key={preset.id} gap={2} wrap="nowrap" pr={4}>
              <Menu.Item style={{ flex: 1, minWidth: 0 }} onClick={() => onLoad(filtersFromSpec(preset.spec))}><Text size="sm" truncate> {preset.name} </Text></Menu.Item>
              <ActionIcon variant="subtle" color="var(--danger)" aria-label={t`Delete saved filter ${presetName}`} onClick={() => removePreset(preset)}>
                <IconTrash size={16} />
              </ActionIcon>
            </Group>
            )
          })}
          <Menu.Divider />
          <Menu.Item leftSection={<IconDeviceFloppy size={16} />} onClick={() => setSaveOpen(true)}><Trans>Save these filters…</Trans></Menu.Item>
          <Menu.Item leftSection={<IconLayoutRows size={16} />} onClick={() => setRailSpec(railDraft ? railDraft() : { source: 'catalogue', filters: current() })}>
            <Trans>Save as a rail…</Trans>
          </Menu.Item>
        </Menu.Dropdown>
      </Menu>
      <SavePresetModal opened={saveOpen} onClose={() => setSaveOpen(false)} current={current} />
      {railSpec && (<CustomRailEditor draft={{ placement: 'discover', spec: railSpec }} onClose={() => setRailSpec(null)} />)}
    </>
  )
}

function SavePresetModal({ opened, onClose, current }:  { opened: boolean; onClose: () => void; current: () => RecommendationFilters }) {
  const { t } = useLingui()
  const create = useCreateDiscoverPreset()
  const [name, setName] = useState('')
  const [error, setError] = useState<string | null>(null)
  const submit = () => {
    const trimmed = name.trim()
    if (!trimmed) { setError(t`Give it a name`); return }
    create.mutate(
      { name: trimmed, spec: current() },
      {
        onSuccess: () => { okToast(now`Filter saved`); setName(''); onClose() }, onError: (err) => setError(errorText(err)),
      },
    )
  }
  return (
    <FormModal opened={opened} onClose={onClose} size={MODAL_SIZE.narrow} title={t`Save filters`}>
      <TextInput
        label={t`Name`} placeholder={t`School romance, no adult cast`} value={name} error={error} data-autofocus
        onChange={(e) => { setName(e.currentTarget.value); setError(null) }} onKeyDown={(e) => { if (e.key === 'Enter') submit() }}
      />
        <ModalFooter>
          <Button variant="default" onClick={onClose}><Trans>Cancel</Trans></Button>
          <Button loading={create.isPending} onClick={submit}><Trans>Save</Trans></Button>
        </ModalFooter>
    </FormModal>
  )
}

export function HiddenContentMenuItem({ onOpen }: { onOpen: () => void }) {
  const { data } = useHiddenContent()
  const count = data?.terms?.length ?? 0
  return <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={onOpen}> {count > 0 ? <Trans>Hidden everywhere ({count})</Trans> : <Trans>Hidden everywhere</Trans>} </Menu.Item>
}

export function HiddenContentModal({ opened, onExited, onClose }:  { opened: boolean; onExited: () => void; onClose: () => void }) {
  const { t } = useLingui()
  const { data, isLoading, isError } = useHiddenContent()
  const save = useSaveHiddenContent()
  const [terms, setTerms] = useState<CatalogueTerm[]>([])
  const dirty = useRef(false)
  useEffect(() => { if (!dirty.current && data) setTerms(data.terms ?? []) }, [data])
  return (
    <FormModal opened={opened} onExitTransitionEnd={onExited} onClose={onClose} size={MODAL_SIZE.default} title={t`Hidden everywhere`} description={
            <Trans>
              Series with any of these never show up on Discover: not in rails, search, recommendations,
              or creator pages. Only you see this list.
            </Trans>
          }>
      {isLoading ? (<Text size="sm" c="var(--ink-3)"><Trans>Loading…</Trans></Text>) : (
          <TermPicker kinds={['genre', 'tag']} tone="exclude" value={terms} onChange={(next) => { dirty.current = true; setTerms(next) }} allowHide={false} />
        )}
        <ModalFooter>
          <Button variant="default" onClick={onClose}><Trans>Cancel</Trans></Button>
          <Button
            loading={save.isPending} disabled={isLoading || isError}
            onClick={() =>
              save.mutate(
                { terms },
                {
                  onSuccess: () => { okToast(now`Hidden list saved`); onClose() },
                },
              )
            }
          >
            <Trans>Save</Trans>
          </Button>
        </ModalFooter>
    </FormModal>
  )
}
