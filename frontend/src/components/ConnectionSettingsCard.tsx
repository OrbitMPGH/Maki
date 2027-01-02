import { useReducer, useState } from 'react'
import type { ReactNode } from 'react'
import type { Icon } from '../lib/icons'
import { Button, PasswordInput, Select, TextInput } from '@mantine/core'
import { SettingsSection } from '../pages/settings/SettingsSection'
import { SaveButton } from './settings/SaveButton'
import { FieldAction } from './settings/FieldAction'
import { useInFold } from './settings/serviceRows'
import { ConnectionStatus, ConnectionTestDetail, ConnectionTestFoot } from './ConnectionSettingsCardStatus'
import { notifications } from '../lib/toast'
import { Trans } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import {
  useConnectionSettings,
  useSaveConnectionSettings,
  useTestConnectionSettings,
  type ConnectionName,
} from '../api/hooks'

export interface ConnectionField {
  key: string
  label: string
  placeholder?: string
  description?: string
  secret?: boolean
  /** Renders a Select instead of a text input. */
  options?: { value: string; label: string }[]
}

type FieldValues = Record<string, string | null>

/** A static list, or one that depends on the current form values (a field that appears or changes placeholder with another field). */
export type ConnectionFields = ConnectionField[] | ((values: FieldValues) => ConnectionField[])

export interface SaveGroup {
  dirty: boolean
  /** Labels of the changed fields, for the heading. */
  unsaved: string[]
  saving: boolean
  /** Saves without a toast of its own; rejects on failure (the global mutation handler reports it). */
  commit: () => Promise<unknown>
  reset: () => void
}

const savedToast = () => notifications.show({ message: now`Saved`, color: 'var(--ok)' })

/** Generic URL+credentials settings card with Test/Save, used for every external service connection. */
export function ConnectionSettingsCard({
  name,
  title,
  description,
  icon,
  hint,
  unneeded,
  fields,
  extra,
  children,
}: {
  name: ConnectionName
  title: string
  description?: string
  /** For the row it is in a section of its tab, with one line on what it is for. */
  icon?: Icon
  hint?: ReactNode
  /** Nothing here would use it: the row then says "Not needed" while it is not set up. */
  unneeded?: boolean
  fields: ConnectionFields
  /** A second set of fields in the same card that saves through its own endpoint. */
  extra?: SaveGroup
  children?: ReactNode
}) {
  const form = useConnectionForm(name, title, fields)
  const extraDirty = extra?.dirty ?? false
  const testKey = name === 'indexer' ? undefined : name
  const inFold = useInFold()

  return (
    <SettingsSection
      id={name}
      title={title}
      description={description}
      icon={icon}
      hint={hint}
      status={form.loaded && <ConnectionStatus testKey={testKey} configured={form.configured} unneeded={unneeded} />}
      dirty={form.dirty || extraDirty}
      unsaved={[...form.unsaved, ...(extra?.unsaved ?? [])]}
      saving={form.saving || (extra?.saving ?? false)}
      onSave={() => {
        const jobs = [form.dirty && form.commit(), extraDirty && extra?.commit()].filter((j) => j instanceof Promise)
        Promise.all(jobs).then(savedToast, () => {})
      }}
      onDiscard={() => {
        form.reset()
        extra?.reset()
      }}
    >
      <ConnectionFieldRow form={form} test={!inFold} />
      {!inFold && <ConnectionTestDetail testKey={testKey} />}
      {children}
      {inFold && (
        <ConnectionTestFoot testKey={testKey}>
          <Button variant="default" loading={form.testing} onClick={form.test}>
            <Trans>Test</Trans>
          </Button>
        </ConnectionTestFoot>
      )}
    </SettingsSection>
  )
}

/** The fields and Test/Save row on their own, for surfaces that frame a connection differently (the setup guide). */
export function ConnectionForm({
  name,
  title,
  fields,
}: {
  name: ConnectionName
  title: string
  fields: ConnectionFields
}) {
  const form = useConnectionForm(name, title, fields)
  return (
    <ConnectionFieldRow form={form}>
      <SaveButton dirty={form.dirty} loading={form.saving} onClick={form.save} onDiscard={form.reset} />
    </ConnectionFieldRow>
  )
}

function useConnectionForm(name: ConnectionName, title: string, allFields: ConnectionFields) {
  const { data: saved } = useConnectionSettings<Record<string, string | null>>(name)
  const save = useSaveConnectionSettings<Record<string, string | null>>(name)
  const test = useTestConnectionSettings<Record<string, string | null>>(name)
  const [values, setValues] = useState<Record<string, string>>({})
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const resolve = (v: FieldValues) => (typeof allFields === 'function' ? allFields(v) : allFields)
  // Loaded during render rather than in an effect, which left one commit with empty fields against
  // the saved ones: the card flashed Unsaved, Discard and Save as it arrived.
  const [loadedFrom, setLoadedFrom] = useState<{ saved: typeof saved; discarded: number } | null>(null)
  if (saved && (loadedFrom?.saved !== saved || loadedFrom.discarded !== discarded)) {
    const next: Record<string, string> = {}
    for (const f of resolve(saved)) next[f.key] = saved[f.key] ?? ''
    setLoadedFrom({ saved, discarded })
    setValues(next)
  }
  const fields = resolve(values)

  const unsaved = saved ? fields.filter((f) => (values[f.key] ?? '') !== (saved[f.key] ?? '')).map((f) => f.label) : []
  const dirty = unsaved.length > 0

  const payload = () =>
    Object.fromEntries(fields.map((f) => [f.key, values[f.key] || null]))

  return {
    fields,
    values,
    loaded: saved !== undefined,
    // A login (no URL) counts once both halves are saved.
    configured: Boolean(saved?.url ?? (saved?.username && saved?.password)),
    setValue: (key: string, value: string) => setValues((v) => ({ ...v, [key]: value })),
    dirty,
    unsaved,
    saving: save.isPending,
    save: () => save.mutate(payload(), { onSuccess: savedToast }),
    commit: () => save.mutateAsync(payload()),
    reset: discard,
    testing: test.isPending,
    test: () =>
      test.mutate(payload(), {
        onSuccess: () => notifications.show({ message: now`${title} is reachable`, color: 'var(--ok)' }),
      }),
  }
}

function ConnectionFieldRow({
  form,
  test = true,
  children,
}: {
  form: ReturnType<typeof useConnectionForm>
  /** False where Test stands apart from the fields. */
  test?: boolean
  children?: ReactNode
}) {
  return (
    <div className="settings-field-grid" data-pairs>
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
          />
        ) : f.secret ? (
          <PasswordInput
            key={f.key}
            autoComplete="new-password"
            label={f.label}
            description={f.description}
            placeholder={f.placeholder}
            value={form.values[f.key] ?? ''}
            onChange={(e) => form.setValue(f.key, e.currentTarget.value)}
          />
        ) : (
          <TextInput
            key={f.key}
            autoComplete="off"
            label={f.label}
            description={f.description}
            placeholder={f.placeholder}
            value={form.values[f.key] ?? ''}
            onChange={(e) => form.setValue(f.key, e.currentTarget.value)}
          />
        ),
      )}
      {test && (
        <FieldAction>
          <Button variant="default" loading={form.testing} onClick={form.test}>
            <Trans>Test</Trans>
          </Button>
          {children}
        </FieldAction>
      )}
    </div>
  )
}
