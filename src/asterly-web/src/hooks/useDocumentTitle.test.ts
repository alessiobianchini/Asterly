import { renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { APP_TITLE, useDocumentTitle } from './useDocumentTitle'

describe('useDocumentTitle', () => {
  afterEach(() => {
    document.title = APP_TITLE
  })

  it('names the screen and the app, and follows the title as it changes', () => {
    const { rerender } = renderHook(({ title }) => useDocumentTitle(title), { initialProps: { title: '#general' as string | null } })
    expect(document.title).toBe('#general · Asterly')

    rerender({ title: 'Settings – Audit' })
    expect(document.title).toBe('Settings – Audit · Asterly')
  })

  it('falls back to the app title when there is nothing specific to say, and when the screen unmounts', () => {
    const { rerender, unmount } = renderHook(({ title }) => useDocumentTitle(title), { initialProps: { title: 'Wiki' as string | null } })
    rerender({ title: null })
    expect(document.title).toBe(APP_TITLE)

    rerender({ title: 'Wiki' })
    unmount()
    expect(document.title).toBe(APP_TITLE)
  })
})
