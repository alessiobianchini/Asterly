import '@testing-library/jest-dom/vitest'
import { afterEach } from 'vitest'

// jsdom storage outlives a test (issue 925): a key written by one test, such as the Turbo banner's per-room Hide flag
// or a sidebar section state, would otherwise change what the next test renders. Reset it after every test so no
// individual file has to remember to.
afterEach(() => {
  localStorage.clear()
  sessionStorage.clear()
})
