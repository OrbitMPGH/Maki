const LOOPBACK_HOSTS = ['localhost', '127.0.0.1', '[::1]']

/** This page is open on the computer Maki runs on. */
export const isLoopback = () => LOOPBACK_HOSTS.includes(window.location.hostname)

/** This page came over plain HTTP from another computer: requiring HTTPS would lock this address out. */
export const isPlainHttp = () => window.location.protocol === 'http:' && !isLoopback()
