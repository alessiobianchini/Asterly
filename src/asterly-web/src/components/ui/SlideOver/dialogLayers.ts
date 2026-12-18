// The dialog layer stack. It lives apart from the components that use it so those
// files export components only, which is what keeps React Fast Refresh working on
// them; the stack itself is module state shared by every dialog in the app.

export const FOCUSABLE_SELECTOR = [
  "button:not(:disabled)",
  "[href]",
  "input:not(:disabled)",
  "select:not(:disabled)",
  "textarea:not(:disabled)",
  '[tabindex]:not([tabindex="-1"]):not(:disabled)',
].join(",")

// Only the dialog that owns focus reacts to keyboard events: without this, one
// Escape would close every dialog stacked on top of each other.
const panelStack: HTMLElement[] = []

// Nested dialogs share document.body: unstacking must not unlock page scrolling
// while a dialog underneath is still open.
let scrollLockCount = 0

function isTopmost(panel: HTMLElement) {
  return panelStack[panelStack.length - 1] === panel
}

// Dialogs that are not SlideOvers (the confirm dialog, for example) still have to
// join the same stack: a confirmation opened on top of a form panel is the layer
// that owns the keyboard, and one Escape must close only it.
export function pushDialogLayer(panel: HTMLElement) {
  panelStack.push(panel)
  scrollLockCount += 1
  document.body.style.overflow = 'hidden'
}

export function popDialogLayer(panel: HTMLElement) {
  const index = panelStack.indexOf(panel)
  if (index >= 0) panelStack.splice(index, 1)
  scrollLockCount = Math.max(0, scrollLockCount - 1)
  if (scrollLockCount === 0) {
    document.body.style.overflow = ''
  }
}

export function isTopDialogLayer(panel: HTMLElement) {
  return isTopmost(panel)
}
