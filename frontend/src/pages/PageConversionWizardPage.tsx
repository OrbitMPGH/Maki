import '../styles/page-conversion.css'
import { useMemo, useRef, useState } from 'react'
import { Button, Group, Menu, Modal, Skeleton, Stack, Switch, Text } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { IconArrowLeft, IconChevronDown, IconPlus } from '../lib/icons'
import { Link, useNavigate } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  MAX_PAGE_CONVERSION_RULES,
  usePageConversion,
  usePageConversionRules,
  usePageConversionScope,
  type PageConversionFormat,
  type PageConversionRule,
  type PageConversionScopeRequest,
  type PageConversionSettings,
  type PageConversionStatus,
  type PageTarget,
  type ScopeBucket,
} from '../api/pageConversion'
import { formatBytes, formatReadingTime } from '../format'
import { PlanTable } from '../components/pageconversion/PlanTable'
import { PlanOptions } from '../components/pageconversion/PlanOptions'
import {
  EstimateDetails,
  Sampling,
  useRangeText,
  usePlanEstimate,
  type PlanEstimate,
} from '../components/pageconversion/PlanEstimate'
import { SaveActions, planChanged } from '../components/pageconversion/SaveActions'
import {
  READING_PLACES,
  READING_PLACE_LABELS,
  gapOf,
  placeOf,
  recommendationsFor,
  recommendedSettings,
  useJpegXlGap,
  type JpegXlGap,
  type ReadingPlace,
} from '../components/pageconversion/recommendation'
import { jpegXlSupported, jpegXlSupportedNow } from '../lib/enhance/jpegXl'
import { FORMAT_LABELS, STOP_LABELS } from '../components/pageconversion/labels'
import { SelectCards } from '../components/SelectCards'
import { RULE_TEMPLATES, newRuleDraft, toRuleDraft, toRuleDtos, type RuleDraft } from '../components/pageconversion/ruleTemplates'
import { PageHeader } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { PanelTitle } from '../components/ui/PanelTitle'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { MODAL_SIZE } from '../components/ui/modalSizes'
import { ModalHeading } from '../components/ui/ModalShell'
import { Callout } from '../components/ui/Callout'
import { useShownInline } from '../lib/inlineErrors'
import { Note } from '../components/ui/Note'
import { ListError } from '../components/ui/ListState'

const SETTINGS_URL = '/settings?tab=library&s=page-conversion'

const COUNT_DEBOUNCE_MS = 400

/**
 * Page conversion on one page: the rules and the default as a table of targets, each opening on
 * the admin's own pages of that kind, with live counts, an estimate, and the only buttons that write.
 * Choices live here until saved.
 */
export default function PageConversionWizardPage() {
  const navigate = useNavigate()
  const { t } = useLingui()
  const { data: status, isError: statusFailed, error: statusError, refetch: refetchStatus, isFetching: statusFetching } =
    usePageConversion()
  const [edits, setEdits] = useState<Partial<PageConversionSettings>>({})
  const { data: savedRules, isError: rulesLoadFailed, error: rulesError, refetch: refetchRules } = usePageConversionRules()
  // A query with no data goes back to pending while it refetches, so the failure is held on screen,
  // its Retry busy, until the new answer is in. Otherwise the whole plan would drop to the skeleton.
  const [rulesRetrying, setRulesRetrying] = useState(false)
  const rulesFailed = rulesLoadFailed || rulesRetrying
  const [ruleEdits, setRuleEdits] = useState<RuleDraft[] | null>(null)
  const loadedRules = useMemo(() => (savedRules?.rules ?? []).map(toRuleDraft), [savedRules])
  const rulesReady = savedRules !== undefined || rulesFailed
  const rules = ruleEdits ?? loadedRules

  const draft: PageConversionSettings | null = status && rulesReady ? { ...status.settings, ...edits } : null

  return (
    <SurfaceFrame width="narrow" pageStyle="operational">
      <PageHeader
        compact
        className="page-conversion-header"
        title={<Trans>Page conversion</Trans>}
        description={
          <Trans>Choose how each kind of file and page is stored, and look at your own pages before anything is rewritten.</Trans>
        }
        actions={
          <Button component={Link} to={SETTINGS_URL} variant="default" leftSection={<IconArrowLeft size={16} />}>
            <Trans>Back to settings</Trans>
          </Button>
        }
      />
      {!status && statusFailed ? (
        <ListError
          title={t`Couldn't load page conversion`}
          error={statusError}
          onRetry={refetchStatus}
          retrying={statusFetching}
        />
      ) : !draft || !status ? (
        // The switch card and the save bar, as the page opens with conversion off; switched on, the
        // plan only adds below them.
        <Stack gap="md" aria-hidden>
          <Panel p="md" mih={78}>
            <Group justify="space-between" wrap="nowrap" align="flex-start">
              <Stack gap={10}>
                <Skeleton h={14} w={120} />
                <Skeleton h={12} w={420} maw="100%" />
              </Stack>
              <Skeleton h={24} w={46} radius="xl" />
            </Group>
          </Panel>
          <Panel p="md" mih={62}>
            <Group justify="space-between" wrap="nowrap">
              <Skeleton h={12} w={320} maw="100%" />
              <Skeleton h={30} w={74} radius="sm" />
            </Group>
          </Panel>
        </Stack>
      ) : (
        <Plan
          value={draft}
          onChange={(changes) => setEdits((previous) => ({ ...previous, ...changes }))}
          rules={rules}
          savedRules={savedRules?.rules ?? []}
          onRulesChange={setRuleEdits}
          rulesFailed={rulesFailed}
          rulesError={rulesError}
          rulesRetrying={rulesRetrying}
          onRetryRules={() => {
            setRulesRetrying(true)
            void refetchRules().finally(() => setRulesRetrying(false))
          }}
          status={status}
          onDone={() => navigate(SETTINGS_URL)}
        />
      )}
    </SurfaceFrame>
  )
}

function Plan({
  value,
  onChange,
  rules,
  savedRules,
  onRulesChange,
  rulesFailed,
  rulesError,
  rulesRetrying,
  onRetryRules,
  status,
  onDone,
}: {
  value: PageConversionSettings
  onChange: (changes: Partial<PageConversionSettings>) => void
  rules: RuleDraft[]
  savedRules: PageConversionRule[]
  onRulesChange: (rules: RuleDraft[]) => void
  rulesFailed: boolean
  rulesError: unknown
  rulesRetrying: boolean
  onRetryRules: () => void
  status: PageConversionStatus
  onDone: () => void
}) {
  const { t } = useLingui()
  // The Callout below shows it, so the query toast stays quiet.
  useShownInline(rulesError, rulesFailed)
  const shortTarget = (target: PageTarget) => {
    const formatName = t(FORMAT_LABELS[target.format])
    const stopName = t(STOP_LABELS[target.stop])
    return t`${formatName} ${stopName}`
  }
  const [lastFormat, setLastFormat] = useState<PageConversionFormat>(value.format ?? 'webp')
  const gap = useJpegXlGap(status.jpegXlAvailable)
  const [pickedPlace, setPickedPlace] = useState<ReadingPlace | null>(null)
  const place = placeOf(value, gap, pickedPlace)
  const recommendations = recommendationsFor(place ?? pickedPlace ?? 'maki', gap)
  // Never set up before: the first switch-on fills in the recommendation instead of WebP High.
  const seeded = useRef(
    status.settings.format !== null || !!status.settings.colourStop || status.library.convertedFiles > 0,
  )
  const pickPlace = (next: ReadingPlace, nextGap: JpegXlGap = gap) => {
    setPickedPlace(next)
    onChange(recommendedSettings(next, nextGap))
  }
  // The browser probe may still be out, and seeding before it answers would pick JPEG XL for a browser without it.
  const seedPlace = () => {
    const seed = (browser: boolean) => pickPlace('maki', gapOf(status.jpegXlAvailable, browser))
    const known = jpegXlSupportedNow()
    if (known !== null) seed(known)
    else void jpegXlSupported().then(seed)
  }
  const [sheetOpen, setSheetOpen] = useState(false)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const estimate = usePlanEstimate(value, rules, sheetOpen)

  const [settledRules] = useDebouncedValue(rules, COUNT_DEBOUNCE_MS)
  const { format, stop, pngLossless, splitHeight, colourFormat, colourStop } = value
  const scopeRequest: PageConversionScopeRequest | null = format
    ? { format, stop, pngLossless, splitHeight, colourFormat, colourStop, rules: toRuleDtos(settledRules) }
    : null
  const counts = usePageConversionScope(
    scopeRequest,
    settledRules.map((rule) => rule.key),
  )
  const scope = counts.data
  const countsStale = settledRules !== rules || counts.isFetching
  // Held through a retry, as the rules failure is above, so Retry stays put and keeps focus.
  const [countsRetrying, setCountsRetrying] = useState(false)
  const countsFailed = counts.isError || countsRetrying
  const ruleBucket = (rule: RuleDraft): ScopeBucket | undefined => {
    const at = scope?.ruleKeys.indexOf(rule.key) ?? -1
    return at >= 0 ? scope?.rules[at] : undefined
  }

  const atLimit = rules.length >= MAX_PAGE_CONVERSION_RULES
  const addRule = (rule: RuleDraft) => onRulesChange([...rules, rule])
  // With the saved rules unknown, saving replaces them, so there is always something to save.
  const changed = rulesFailed || planChanged(value, status.settings, rules, savedRules)

  return (
    <Stack gap="md">
      <Panel p="md">
        <Stack gap="md">
          <Group justify="space-between" align="flex-start" wrap="nowrap" gap="md">
            <Stack gap={2}>
              <PanelTitle order={2}>
                <Trans>Convert pages</Trans>
              </PanelTitle>
              <Text size="sm" c="var(--ink-3)" className="panel-title-note">
                {format ? (
                  <Trans>
                    Rules are checked from the top, and the first one a file matches decides what happens to it. A
                    series set to Never or to a fixed quality in its menu ignores the rules.
                  </Trans>
                ) : (
                  <Trans>Pages stay as they are downloaded. Files already converted stay converted.</Trans>
                )}
              </Text>
            </Stack>
            <Switch
              size="md"
              aria-label={t`Convert pages`}
              checked={!!format}
              onChange={(event) => {
                if (event.currentTarget.checked) {
                  if (seeded.current) onChange({ format: lastFormat })
                  else seedPlace()
                  seeded.current = true
                } else {
                  if (format) setLastFormat(format)
                  onChange({ format: null })
                }
              }}
            />
          </Group>

          {rulesFailed && (
            <Callout
              tone="warn"
              role="alert"
              actions={
                <Button size="xs" variant="default" loading={rulesRetrying} onClick={onRetryRules}>
                  <Trans>Retry</Trans>
                </Button>
              }
            >
              <Trans>Saved rules could not be loaded; saving will replace them.</Trans>
            </Callout>
          )}

          {format && scopeRequest && (
            <>
              <Stack gap={6}>
                <Text size="sm" fw={600}>
                  <Trans>Where do you read?</Trans>
                </Text>
                <SelectCards<ReadingPlace | ''>
                  fillLeft
                  cols={{ base: 1, sm: 3 }}
                  value={place ?? ''}
                  onChange={(next) => next && pickPlace(next)}
                  options={READING_PLACES.map((option) => {
                    const r = recommendationsFor(option, gap)
                    const grey = shortTarget(r.grey.target)
                    const colour = shortTarget(r.colour.target)
                    return {
                      value: option,
                      title: t(READING_PLACE_LABELS[option]),
                      subtitle: t`${grey} for black-and-white, ${colour} for colour`,
                    }
                  })}
                />
                <Text size="xs" c="var(--ink-3)">
                  {place ? (
                    <Trans>Sets the targets for files no rule covers.</Trans>
                  ) : (
                    <Trans>The targets for files no rule covers match none of these places; picking one replaces them.</Trans>
                  )}
                </Text>
              </Stack>
              <PlanTable
                value={{ ...value, format }}
                onChange={onChange}
                rules={rules}
                onRulesChange={onRulesChange}
                scopeRequest={scopeRequest}
                ruleBucket={ruleBucket}
                defaultBucket={scope?.default}
                countsStale={countsStale}
                estimate={estimate}
                recommendations={recommendations}
                onSheetChange={setSheetOpen}
              />

              <Group gap="sm">
                <Button
                  variant="default"
                  size="xs"
                  leftSection={<IconPlus size={16} />}
                  disabled={atLimit}
                  onClick={() => addRule(newRuleDraft({ stop }, value))}
                >
                  <Trans>Add rule</Trans>
                </Button>
                <Menu position="bottom-start" withinPortal>
                  <Menu.Target>
                    <Button variant="subtle" size="xs" rightSection={<IconChevronDown size={16} />} disabled={atLimit}>
                      <Trans>Start from a template</Trans>
                    </Button>
                  </Menu.Target>
                  <Menu.Dropdown>
                    {RULE_TEMPLATES.map((template) => (
                      <Menu.Item
                        key={template.id}
                        onClick={() => addRule(newRuleDraft({ name: t(template.title), ...template.rule }, value))}
                      >
                        <Text size="sm">{t(template.title)}</Text>
                        <Text size="xs" c="var(--ink-3)">
                          {t(template.hint)}
                        </Text>
                      </Menu.Item>
                    ))}
                  </Menu.Dropdown>
                </Menu>
              </Group>

              <ScopeNotes scope={scope} />
              {countsFailed && (
                <Note
                  tone="danger"
                  role="alert"
                  action={
                    <Button
                      size="compact-xs"
                      variant="default"
                      loading={countsRetrying}
                      onClick={() => {
                        setCountsRetrying(true)
                        void counts.refetch().finally(() => setCountsRetrying(false))
                      }}
                    >
                      <Trans>Retry</Trans>
                    </Button>
                  }
                >
                  <Trans>The counts could not be loaded. The rules still save as you wrote them.</Trans>
                </Note>
              )}
            </>
          )}
        </Stack>
      </Panel>

      {format && (
        <Panel p="md">
          <PlanOptions value={value} onChange={onChange} />
        </Panel>
      )}

      <div className="pc-plan-footer">
        <FooterSummary on={!!format} estimate={estimate} />
        <Group gap="sm" justify="flex-end" ml="auto">
          {format && (estimate.result || estimate.broken || estimate.startFailed) && (
            <Button variant="subtle" onClick={() => setDetailsOpen(true)}>
              <Trans>Details</Trans>
            </Button>
          )}
          <SaveActions value={value} rules={rules} changed={changed} status={status} onDone={onDone} />
        </Group>
      </div>

      <Modal
        opened={detailsOpen}
        onClose={() => setDetailsOpen(false)}
        title={
          <ModalHeading
            title={<Trans>What the pass would do</Trans>}
            description={<Trans>Sizes come from encoding a sample of each row's files. Nothing is changed.</Trans>}
          />
        }
        size={MODAL_SIZE.wide}
        centered
      >
        <EstimateDetails plan={estimate} onClose={() => setDetailsOpen(false)} />
      </Modal>
    </Stack>
  )
}

/** "477 files, 78 GB now, about 53 GB after", how sure that is and how long, or how far the estimate has got. */
function FooterSummary({ on, estimate }: { on: boolean; estimate: PlanEstimate }) {
  const range = useRangeText()
  if (!on) {
    return (
      <Text size="sm" c="var(--ink-3)">
        <Trans>Conversion is off. Files converted earlier stay as they are.</Trans>
      </Text>
    )
  }

  const totals = estimate.result?.total ?? null
  if (!totals) {
    if (estimate.running) {
      return (
        <div className="pc-plan-footer-sampling">
          <Sampling estimate={estimate.estimate} starting={estimate.starting} />
        </div>
      )
    }
    return (
      <Text size="sm" c="var(--ink-3)">
        {estimate.broken || estimate.startFailed ? (
          <Trans>The estimate did not finish. Open the details to try again.</Trans>
        ) : (
          <Trans>Sizes appear here once Maki has sampled your files.</Trans>
        )}
      </Text>
    )
  }

  const now = formatBytes(totals.bytes)
  const expected = totals.sampled ? formatBytes(totals.expected) : null
  const likely = range(totals.expectedLow, totals.expectedHigh, formatBytes)
  const time = formatReadingTime(totals.seconds)
  const timeRange = range(totals.secondsLow, totals.secondsHigh, formatReadingTime)
  return (
    <Stack gap={2} style={{ opacity: estimate.stale ? 0.6 : 1 }} aria-live="polite">
      <Text fw={600}>
        {totals.files === 0 ? (
          <Trans>Nothing to convert</Trans>
        ) : expected ? (
          <Plural
            value={totals.files}
            one={`# file, ${now} now, about ${expected} after`}
            other={`# files, ${now} now, about ${expected} after`}
          />
        ) : (
          <Plural value={totals.files} one={`# file, ${now}`} other={`# files, ${now}`} />
        )}
      </Text>
      <Text size="xs" c="var(--ink-3)">
        {estimate.running ? (
          <Trans>Updating for your latest changes</Trans>
        ) : estimate.stale ? (
          <Trans>From before your latest changes</Trans>
        ) : expected && totals.seconds > 0 ? (
          <Trans>
            Likely {likely}. Takes about {time} on this server ({timeRange}).
          </Trans>
        ) : expected ? (
          <Trans>Likely {likely}.</Trans>
        ) : null}
      </Text>
    </Stack>
  )
}

function ScopeNotes({ scope }: { scope: ReturnType<typeof usePageConversionScope>['data'] }) {
  if (!scope) return null
  const overridesSize = formatBytes(scope.overrides.bytes)
  const compactSize = formatBytes(scope.alreadyCompact.bytes)
  const earlierSize = formatBytes(scope.convertedEarlier.bytes)
  return (
    <Stack gap={4} aria-live="polite">
      {scope.overrides.files > 0 && (
        <Text size="sm" c="var(--ink-3)">
          <Plural
            value={scope.overrides.files}
            one={`# file is in a series with its own setting, which wins over the rules (${overridesSize}).`}
            other={`# files are in series with their own setting, which wins over the rules (${overridesSize}).`}
          />
        </Text>
      )}
      {scope.alreadyCompact.files > 0 && (
        <Text size="sm" c="var(--ink-3)">
          <Plural
            value={scope.alreadyCompact.files}
            one={`# file is already WebP, AVIF or JPEG XL and is left as it is (${compactSize}).`}
            other={`# files are already WebP, AVIF or JPEG XL and are left as they are (${compactSize}).`}
          />
        </Text>
      )}
      {scope.convertedEarlier.files > 0 && (
        <Text size="sm" c="var(--ink-3)">
          <Plural
            value={scope.convertedEarlier.files}
            one={`# file was converted earlier and stays as it is (${earlierSize}).`}
            other={`# files were converted earlier and stay as they are (${earlierSize}).`}
          />
        </Text>
      )}
    </Stack>
  )
}
