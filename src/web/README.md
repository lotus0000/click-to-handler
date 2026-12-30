# click-to-handler

Browser integration and Vite dev-server plugin for [click-to-handler](https://github.com/lotus0000/click-to-handler) that links UI clicks and requests to your local ASP.NET Core backend traces.

## Install and add to Vite

```bash
npm install -D click-to-handler
```

```ts
// vite.config.ts
import { clickToHandler } from 'click-to-handler/vite'

export default defineConfig({
  plugins: [react(), clickToHandler()],
})
```

The plugin runs only in the Vite dev server and is excluded from production builds, `vite preview`, and Vitest.

Documentation and source: <https://github.com/lotus0000/click-to-handler>
