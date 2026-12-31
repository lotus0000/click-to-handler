# click-to-handler

**Click a button in your React app. See the request, the ASP.NET Core handler and the database calls it ran. Open the source in your editor, or ask your coding agent why it failed.**

![A click on "Create Order" in a small shop shows the request, the endpoint, the handler, three database calls and the handler's source. A second click on "Create Order (out of stock)" shows the failing steps, the exception and the line that threw it, with the pointer resting on "Open in VS Code".](https://raw.githubusercontent.com/lotus0000/click-to-handler/main/docs/images/demo.gif)

Browser integration and Vite 6+ dev-server plugin for [click-to-handler](https://github.com/lotus0000/click-to-handler) that links UI clicks and requests to your local ASP.NET Core backend traces.

## Install and add to Vite

In the folder of your frontend:

```bash
npm install -D click-to-handler
```

```ts
// vite.config.ts
import react from '@vitejs/plugin-react'
import { clickToHandler } from 'click-to-handler/vite'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react(), clickToHandler()],
})
```

The plugin runs only in the Vite dev server and is excluded from production builds, `vite preview`, and Vitest.

Does your page call the API on another origin, without a Vite proxy? Join both sides with `clickToHandler({ propagateTo: ['https://localhost:7042'] })`; the API's CORS policy must allow the `traceparent` header.

Documentation and source: <https://github.com/lotus0000/click-to-handler>
