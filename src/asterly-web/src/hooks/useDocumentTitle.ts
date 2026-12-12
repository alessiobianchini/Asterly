import { useEffect } from 'react'

export const APP_TITLE = 'Asterly — Multi-Agent Workspace'

/** Names the browser tab after the current screen, so tabs, history and screen readers can tell screens apart (WCAG 2.4.2). */
export function useDocumentTitle(title: string | null | undefined): void {
  useEffect(() => {
    document.title = title ? `${title} · Asterly` : APP_TITLE
    return () => {
      document.title = APP_TITLE
    }
  }, [title])
}
