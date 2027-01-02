import { useMediaQuery } from '@mantine/hooks'

/** Whether the window is phone-wide: below Mantine's `sm`, where the bar at the bottom stands in for the sidebar. */
export function usePhoneWidth(): boolean {
  return useMediaQuery('(max-width: 47.9375em)', false, { getInitialValueInEffect: false }) ?? false
}
