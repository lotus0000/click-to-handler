import { defineConfig } from '@playwright/test'
import { connectionString, ports, recorderFile, repo, urls } from './env'

const collectorEndpoint = `http://127.0.0.1:${ports.collector}/v1/traces`
const q = (value: string) =>
  process.platform === 'win32' ? JSON.stringify(value) : `'${value.replace(/'/g, `'\\''`)}'`
const sampleEnv = (port: number) => ({
  ASPNETCORE_URLS: `http://127.0.0.1:${port}`,
  ASPNETCORE_ENVIRONMENT: 'Development',
  ClickToHandler__Endpoint: collectorEndpoint,
})

export default defineConfig({
  testDir: './specs',
  workers: 1,
  timeout: 90_000,
  expect: { timeout: 20_000 },
  reporter: [['list']],
  use: { viewport: { width: 1440, height: 900 }, trace: 'retain-on-failure' },
  webServer: [
    {
      command: `dotnet run --project ${q(`${repo}/src/ClickToHandler.Collector`)} -- --urls http://127.0.0.1:${ports.collector} --source-root ${q(`${repo}/samples`)} --editor code-server --editor-command ${q(`${repo}/tests/e2e/recorder-editor.sh`)}`,
      url: `${urls.viewer}api/info`,
      env: { CLICK_TO_HANDLER_RECORDER_FILE: recorderFile },
      timeout: 240_000,
    },
    {
      command: `dotnet run --project ${q(`${repo}/samples/MinimalApiSample`)} --no-launch-profile`,
      url: `http://127.0.0.1:${ports.api}/api/products`,
      env: { ...sampleEnv(ports.api), ConnectionStrings__Shop: connectionString },
      timeout: 240_000,
    },
    {
      command: `dotnet run --project ${q(`${repo}/samples/ControllerSample`)} --no-launch-profile`,
      url: `${urls.controller}api/orders`,
      env: sampleEnv(ports.controller),
      timeout: 240_000,
    },
    {
      command: `dotnet run --project ${q(`${repo}/tests/e2e/OtherOriginApi`)} --no-launch-profile`,
      url: `${urls.otherOrigin}ready`,
      env: { ...sampleEnv(ports.otherOrigin), PageOrigin: urls.app.replace(/\/$/, '') },
      timeout: 240_000,
    },
    {
      command: `npx vite --port ${ports.web} --strictPort --host 127.0.0.1`,
      cwd: `${repo}/samples/MinimalApiSample.Web`,
      url: urls.app,
      env: { SAMPLE_API: `http://127.0.0.1:${ports.api}`, CLICK_TO_HANDLER_COLLECTOR: `http://127.0.0.1:${ports.collector}` },
      timeout: 120_000,
    },
  ],
})
