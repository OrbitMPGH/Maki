import type { ReactNode } from 'react'
import { Button, PasswordInput, Select, Stack, Text, TextInput } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import type { IndexerBackend } from '../../api/hooks'
import { SaveButton } from './SaveButton'
import { FieldAction } from './FieldAction'
import { INDEXER_BACKENDS, useIndexerForm, type IndexerForm as IndexerFormState } from './useIndexerForm'

export function IndexerFieldRow({
  form,
  status,
  test = true,
  children,
}: {
  form: IndexerFormState
  /** Goes straight under the fields, where the other connection cards show their last test. */
  status?: ReactNode
  /** False where Test stands apart from the fields. */
  test?: boolean
  children?: ReactNode
}) {
  const { t } = useLingui()
  const placeholder = INDEXER_BACKENDS.find((b) => b.value === form.selected)?.placeholder
  return (
    <Stack gap="xs">
      <div className="settings-field-grid" data-pairs>
        <Select
          label={t`Indexer`}
          data={INDEXER_BACKENDS.map(({ value, label }) => ({ value, label }))}
          value={form.selected ?? null}
          allowDeselect={false}
          onChange={(v) => v && form.choose(v as IndexerBackend)}
        />
        <TextInput
          autoComplete="off"
          label={t`URL`}
          placeholder={placeholder}
          value={form.url}
          disabled={!form.loaded}
          onChange={(e) => form.setUrl(e.currentTarget.value)}
        />
        <PasswordInput
          autoComplete="new-password"
          label={t`API key`}
          value={form.apiKey}
          disabled={!form.loaded}
          onChange={(e) => form.setApiKey(e.currentTarget.value)}
        />
        {test && (
          <FieldAction>
            <Button variant="default" loading={form.testing} disabled={!form.loaded} onClick={form.test}>
              <Trans>Test</Trans>
            </Button>
            {children}
          </FieldAction>
        )}
      </div>
      {status}
      <Text size="sm" c="var(--ink-3)">
        <Trans>
          Only one indexer is used at a time. Switching makes release suggestions you dismissed
          earlier stop matching, because Prowlarr and Jackett number releases differently.
        </Trans>
      </Text>
    </Stack>
  )
}

/** The fields and Save on their own, for the setup guide. */
export function IndexerForm() {
  const form = useIndexerForm()
  return (
    <IndexerFieldRow form={form}>
      <SaveButton dirty={form.dirty} loading={form.saving} onClick={form.save} onDiscard={form.reset} />
    </IndexerFieldRow>
  )
}
