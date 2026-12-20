export const toastsSaying = (text: string) => [...document.querySelectorAll('.maki-toast')].filter((toast) => toast.textContent?.includes(text))
export const pastTheClaimWindow = () => new Promise((resolve) => setTimeout(resolve, 600))
