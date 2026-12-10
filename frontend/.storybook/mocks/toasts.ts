/** Toasts on screen whose text includes `text`, for stories that check an error is said only once. */
export const toastsSaying = (text: string) =>
  [...document.querySelectorAll('.maki-toast')].filter((toast) => toast.textContent?.includes(text))

/** Waits past the window in which a component can claim a query error as shown in place. */
export const pastTheClaimWindow = () => new Promise((resolve) => setTimeout(resolve, 600))
