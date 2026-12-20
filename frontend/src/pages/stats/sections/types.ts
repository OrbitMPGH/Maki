import type { DateRange, RangePreset } from '../StatsRange'

export interface StatsSectionProps { userId?: number; range: DateRange; previous: DateRange | null; preset: RangePreset; windowLabel: string }
