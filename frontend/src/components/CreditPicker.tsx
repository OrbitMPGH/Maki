import { useState } from 'react'
import { useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { MultiSelect } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { useCreditSuggestions, type CatalogueCredit } from '../api/hooks'
import { useLabel } from '../i18n-context'
import { errorText } from '../api/errorText'
import { useShownInline } from '../lib/inlineErrors'

export const CREDIT_ROLE_LABELS: Record<string, MessageDescriptor> = { author: msg`Story`, artist: msg`Art`, studio: msg`Studio`, }
const SEP = '\u0001'
const valueOf = (c: CatalogueCredit) => `${c.role ?? ''}${SEP}${c.name}`
function creditOf(value: string): CatalogueCredit { const [role, name] = value.split(SEP); return role ? { name, role: role as CatalogueCredit['role'] } : { name } }

export function CreditPicker({ value, onChange }:  { value: CatalogueCredit[]; onChange: (value: CatalogueCredit[]) => void }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [search, setSearch] = useState('')
  const [debounced] = useDebouncedValue(search, 250)
  const { data: suggestions, isFetching, isError, error } = useCreditSuggestions(debounced)
  const [open, setOpen] = useState(false)
  useShownInline(error, isError && open)
  const labelOf = (c: CatalogueCredit) => c.role ? `${c.name} (${renderLabel(CREDIT_ROLE_LABELS[c.role] ?? c.role)})` : c.name
  const options = new Map<string, string>()
  for (const c of value) options.set(valueOf(c), labelOf(c))
  for (const s of suggestions ?? []) {
    const key = valueOf({ name: s.name })
    if (!options.has(key)) options.set(key, s.name)
  }
  const data = [...options].map(([v, label]) => ({ value: v, label }))
  return (
    <MultiSelect
      label={t`Creators and studios`} description={t`Titles credited to any of them.`} placeholder={value.length ? undefined : t`Search by name`} data={data}
      value={value.map(valueOf)} onChange={(values) => onChange(values.map(creditOf))} searchable onDropdownOpen={() => setOpen(true)}
      onDropdownClose={() => setOpen(false)} searchValue={search} onSearchChange={setSearch} filter={({ options }) => options}
      nothingFoundMessage={ debounced.trim().length < 2 ? t`Type to search…` : isError ? errorText(error) : isFetching ? t`Searching…` : t`No matches` }
      hidePickedOptions clearable maxDropdownHeight={260}
    />
  )
}
