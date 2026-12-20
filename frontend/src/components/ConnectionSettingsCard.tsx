import { DefBtn } from '@/components/ui/Text'
import { useReducer, useState } from 'react'
import type { ReactNode } from 'react'
import { Group, PasswordInput, Select, TextInput } from '@mantine/core'
import { SettingsSection } from '@/pages/settings/SettingsSection'
import { SaveButton } from './settings/SaveButton'
import { FieldAction } from './settings/FieldAction'
import { ConnectionStatus, ConnectionTestDetail } from './ConnectionSettingsCardStatus'
import { okToast } from '@/lib/toast'
import { Trans } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { useConnectionSettings, useSaveConnectionSettings, useTestConnectionSettings, type ConnectionName } from '@/api/hooks'

export interface ConnectionField {
  key: string; label: string; placeholder?: string; description?: string; secret?: boolean; options?: { value: string; label: string }[];
}
type FieldValues = Record<string, string | null>
export type ConnectionFields = ConnectionField[] | ((values: FieldValues) => ConnectionField[])
export interface SaveGroup { dirty: boolean; saving: boolean; commit: () => Promise<unknown>; reset: () => void }
const savedToast = () => okToast(now`Saved`)

export function ConnectionSettingsCard({ name, title, description, fields, extra, children }:  { name: ConnectionName; title: string; description?: string; fields: ConnectionFields; extra?: SaveGroup; children?: ReactNode }) {
  const form = useConnectionForm(name, title, fields)
  const extraDirty = extra?.dirty ?? false
  const testKey = name === 'indexer' ? undefined : name
  return (
    <SettingsSection
      id={name} title={title} description={description} status={form.loaded && <ConnectionStatus testKey={testKey} configured={form.configured} />}
      dirty={form.dirty || extraDirty} saving={form.saving || (extra?.saving ?? false)}
      onSave={() => { const jobs = [form.dirty && form.commit(), extraDirty && extra?.commit()].filter((j) => j instanceof Promise); Promise.all(jobs).then(savedToast, () => {}) }}
      onDiscard={() => { form.reset(); extra?.reset() }}
    >
      <ConnectionFieldRow form={form} />
      <ConnectionTestDetail testKey={testKey} />
      {children}
    </SettingsSection>
  )
}

export function ConnectionForm({ name, title, fields }:  { name: ConnectionName; title: string; fields: ConnectionFields }) {
  const form = useConnectionForm(name, title, fields)
  return <ConnectionFieldRow form={form}> <SaveButton dirty={form.dirty} loading={form.saving} onClick={form.save} onDiscard={form.reset} /> </ConnectionFieldRow>
}

function useConnectionForm(name: ConnectionName, title: string, allFields: ConnectionFields) {
  const { data: saved } = useConnectionSettings<Record<string, string | null>>(name)
  const save = useSaveConnectionSettings<Record<string, string | null>>(name)
  const test = useTestConnectionSettings<Record<string, string | null>>(name)
  const [values, setValues] = useState<Record<string, string>>({})
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const resolve = (v: FieldValues) => (typeof allFields === 'function' ? allFields(v) : allFields)
  const [loadedFrom, setLoadedFrom] = useState<{ saved: typeof saved; discarded: number } | null>(null)
  if (saved && (loadedFrom?.saved !== saved || loadedFrom.discarded !== discarded)) {
    const next: Record<string, string> = {}
    for (const f of resolve(saved)) next[f.key] = saved[f.key] ?? ''
    setLoadedFrom({ saved, discarded })
    setValues(next)
  }
  const fields = resolve(values)
  const dirty = saved !== undefined && fields.some((f) => (values[f.key] ?? '') !== (saved[f.key] ?? ''))
  const payload = () => Object.fromEntries(fields.map((f) => [f.key, values[f.key] || null]))
  return {
    fields, values, loaded: saved !== undefined, configured: Boolean(saved?.url), setValue: (key: string, value: string) => setValues((v) => ({ ...v, [key]: value })), dirty,
    saving: save.isPending, save: () => save.mutate(payload(), { onSuccess: savedToast }), commit: () => save.mutateAsync(payload()), reset: discard, testing: test.isPending,
    test: () => test.mutate(payload(), { onSuccess: () => okToast(now`${title} is reachable`), }),
  }
}

function ConnectionFieldRow({ form, children }:  { form: ReturnType<typeof useConnectionForm>; children?: ReactNode }) {
  return (
    <Group align="flex-end" wrap="wrap" className="settings-field-row">
      {form.fields.map((f) =>
        f.options ? (
          <Select
            key={f.key}
            label={f.label}
            description={f.description}
            placeholder={f.placeholder}
            data={f.options}
            value={form.values[f.key] || null}
            allowDeselect={false}
            onChange={(v) => form.setValue(f.key, v ?? '')}
            style={{ flex: 1, minWidth: 180 }}
          />
        ) : f.secret ? (
          <PasswordInput
            key={f.key} autoComplete="new-password" label={f.label} description={f.description} placeholder={f.placeholder}
            value={form.values[f.key] ?? ''} onChange={(e) => form.setValue(f.key, e.currentTarget.value)} style={{ flex: 1, minWidth: 180 }}
          />
        ) : (
          <TextInput
            key={f.key} autoComplete="off" label={f.label} description={f.description} placeholder={f.placeholder}
            value={form.values[f.key] ?? ''} onChange={(e) => form.setValue(f.key, e.currentTarget.value)} style={{ flex: 1, minWidth: 180 }}
          />
        ),
      )}
      <FieldAction><DefBtn loading={form.testing} onClick={form.test}><Trans>Test</Trans></DefBtn>{children}</FieldAction>
    </Group>
  )
}
