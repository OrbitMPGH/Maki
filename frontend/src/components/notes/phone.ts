import { useMediaQuery } from '@mantine/hooks'

export const PHONE_QUERY = '(max-width: 36em)'

export function usePhoneSheet(): boolean { return useMediaQuery(PHONE_QUERY, false, { getInitialValueInEffect: false }) ?? false }
