import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import { defineConfig } from 'vite'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    proxy: {
      '/api': {
        target:
          process.env.services__mafbot_api__https__0 ||
          process.env.services__mafbot_api__http__0 ||
          process.env['MAFBOT_API_HTTPS'] ||
          process.env['MAFBOT_API_HTTP'] ||
          'http://localhost:5288',
        changeOrigin: true,
        secure: false,
      },
    },
  },
})
