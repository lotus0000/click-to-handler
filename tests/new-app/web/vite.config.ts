import react from '@vitejs/plugin-react'
import { clickToHandler } from 'click-to-handler/vite'
import { defineConfig } from 'vite'

const api = process.env.API_URL || 'http://127.0.0.1:5000'

export default defineConfig({
  plugins: [react(), clickToHandler()],
  server: {
    proxy: {
      '/api': api,
    },
  },
})
