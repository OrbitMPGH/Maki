import type { PageConversionSample } from '../../api/pageConversion'

export interface CompareChoice { custom: PageConversionSample | null; active: string | null }
export const emptyCompareChoice: CompareChoice = { custom: null, active: null }
export const sampleKey = (s: PageConversionSample) => `${s.fileId}:${s.page}`
