import { describe, expect, it } from 'vitest'
import indexHtml from '../index.html?raw'
import manifestJson from '../public/manifest.webmanifest?raw'
import serviceWorker from '../public/sw.js?raw'
import mainTsx from './main.tsx?raw'

const publicFiles = Object.keys(import.meta.glob('../public/*'))

// Edge/Chrome only offer "Install Asterly" when these hold; a broken manifest fails silently in the browser.
describe('PWA installability', () => {
  const manifest = JSON.parse(manifestJson) as {
    name: string
    start_url: string
    display: string
    icons: { src: string; sizes: string }[]
  }

  it('links the manifest from index.html', () => {
    expect(indexHtml).toContain('<link rel="manifest" href="/manifest.webmanifest" />')
  })

  it('declares a standalone app with 192px and 512px icons that exist', () => {
    expect(manifest.name).toBeTruthy()
    expect(manifest.start_url).toBe('/')
    expect(manifest.display).toBe('standalone')
    for (const size of ['192x192', '512x512']) {
      const icon = manifest.icons.find((i) => i.sizes === size)
      expect(icon, size).toBeDefined()
      expect(publicFiles).toContain(`../public${icon!.src}`)
    }
  })

  it('registers the service worker it ships', () => {
    expect(mainTsx).toContain("register('/sw.js')")
    expect(serviceWorker).toContain("addEventListener('install'")
  })
})
