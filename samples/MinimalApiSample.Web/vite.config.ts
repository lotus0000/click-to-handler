/// <reference types="vitest/config" />
import react from '@vitejs/plugin-react'
import { clickToHandler } from 'click-to-handler/vite'
import { defineConfig, loadEnv } from 'vite'

export default defineConfig(({ command, mode }) => {
  // Behind a path proxy (code-server's /absproxy/5181/), DEV_PUBLIC_URL is the address the browser uses.
  const env = command === 'serve' ? loadEnv(mode, import.meta.dirname, '') : {}
  const publicUrl = env.DEV_PUBLIC_URL ? new URL(env.DEV_PUBLIC_URL) : undefined
  const base = publicUrl ? publicUrl.pathname.replace(/\/?$/, '/') : '/'
  const api = env.SAMPLE_API || 'http://127.0.0.1:5180'

  return {
    base,
    plugins: [react(), clickToHandler()],
    server: {
      allowedHosts: publicUrl ? [publicUrl.hostname] : [],
      hmr: publicUrl ? { clientPort: Number(publicUrl.port) || (publicUrl.protocol === 'https:' ? 443 : 80) } : undefined,
      // API calls go through the dev server so they are same-origin and carry traceparent without CORS.
      proxy: {
        [`${base}api`]: { target: api, rewrite: (url: string) => url.slice(base.length - 1) },
      },
    },
    test: { environment: 'jsdom' },
  }
})
