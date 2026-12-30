# click-to-handler 使用教學

[English version](usage.en.md)

## 套件發佈與安裝來源

套件已發佈至 **nuget.org** 與 **npmjs.com**，同時也會將相同的 `.nupkg` 與 `.tgz` 檔案附在
[`lotus0000/click-to-handler`](https://github.com/lotus0000/click-to-handler/releases) 的 GitHub Release 中：

| 套件 | 來源 | 用途 |
| --- | --- | --- |
| `ClickToHandler` | nuget.org（.NET tool） | 本機 collector 與 viewer（`click-to-handler`） |
| `ClickToHandler.AspNetCore` | nuget.org | ASP.NET Core 後端整合（僅限 Debug） |
| `ClickToHandler.Otlp` | nuget.org | 內部 OTLP protobuf 輔助套件（會由上述套件自動帶入） |
| `click-to-handler` | npmjs.com | 瀏覽器整合與 `click-to-handler/vite` 開發伺服器外掛 |

需求：.NET 10 SDK（或 .NET 11+，CLI 工具支援 major roll-forward）與 Node 20+（建議 Node 24；範例 demo 另需 Docker
執行 Postgres）。安裝套件不會自動啟動任何背景服務。

若需要離線或本機打包版本，可從 GitHub Release 下載 `.nupkg` / `.tgz`，或在 repo 內執行 `scripts/pack-local.sh`。

## 先跑範例

```bash
scripts/demo.sh
```

開啟終端列出的 app 與 viewer 網址，點 **Create Order**，再在 viewer 查看 interaction、HTTP、endpoint/handler 和資料庫操作。
選取 handler 查看原始碼，使用 **Open in …** 在編輯器開檔。點 out-of-stock 按鈕觀察失敗請求。按 Ctrl+C 停止範例。

遠端 code-server：

```bash
CLICK_TO_HANDLER_PUBLIC_BASE=https://code.example.com/absproxy scripts/demo.sh
```

將範例網域換成實際的 code-server 位址；必須保留登入保護，不要公開 collector。

## 接入自己的專案

完整選項見 [integration.md](integration.md)。精簡設定只需三個指令與兩行程式碼：

1. 全域安裝一次 collector 工具：

   ```bash
   dotnet tool install -g ClickToHandler
   ```

2. 後端 — 在 `.csproj` 加入僅限 Debug 的套件參考，並在 `Program.cs` 呼叫 `builder.AddClickToHandler()`：

   ```xml
   <PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
   ```

   ```csharp
   #if CLICK_TO_HANDLER
   builder.AddClickToHandler();
   #endif
   ```

3. 前端（Vite）— 安裝套件並在 `vite.config.ts` 加入 `clickToHandler()` 外掛：

   ```bash
   npm install -D click-to-handler
   ```

   ```ts
   import { clickToHandler } from 'click-to-handler/vite'

   export default defineConfig({ plugins: [react(), clickToHandler()] })
   ```

   一般的 `fetch` 與 `XMLHttpRequest`（包含未額外設定的 Axios 實例）都會自動依時間關聯到點擊，不需額外程式碼；
   只有在使用 `trackInteraction` 搭配 `ix.axiosConfig()` 做精確關聯時才需要呼叫 `instrumentAxios`。

4. 在應用程式資料夾啟動 collector：

   ```bash
   click-to-handler
   ```

   開啟終端印出的 viewer 網址（預設 `http://127.0.0.1:4318/`），正常啟動後端 API 與 Vite 開發伺服器並點擊畫面即可。

工具若已安裝過，更新請使用 `dotnet tool update -g ClickToHandler`。

## 什麼都沒有顯示時

- **viewer / collector 尚未啟動：** 開不了 viewer 頁面，且 Vite 終端會印出一行提示找不到 collector — 到應用程式資料夾執行 `click-to-handler`。
- **應用程式以 Release 或非 Development 模式執行：** Release 不會編譯進 click-to-handler，且預設僅在 Development 啟用，因此看不到後端 span — 請改用 Debug 並設 `ASPNETCORE_ENVIRONMENT=Development`（或在 Debug 設定 `ClickToHandler:Enabled=true`）。
- **4318 連接埠已被占用：** `click-to-handler` 會以結束碼 2 退出並提示連接埠被占用 — 改用 `--urls http://127.0.0.1:<port>` 啟動，並同步設定後端的 `ClickToHandler:Endpoint` 與前端的 `CLICK_TO_HANDLER_COLLECTOR`（或 Vite 外掛的 `collector` 選項）。
- **應用程式本身已有 OpenTelemetry sampler：** viewer 會顯示橫幅且只出現被取樣的請求 — 在 Development 改用 `AlwaysOnSampler` 即可看到每個請求。
- **請求在點擊超過 1 秒後才發出：** 請求會顯示在「No interaction」而非該次點擊底下 — 調高 `clickToHandler({ windowMs })` 或用 `trackInteraction` 包住流程。
- **請求送到不同 origin：** 瀏覽器與後端會分成兩筆沒有關聯的 trace — 透過 Vite proxy 轉送 API，或在 `clickToHandler({ propagateTo: ['https://api.example'] })` 允許該 origin。

## 怎麼判讀、驗收

只能把實際 recorded span 當作執行證據；routing metadata、時間推測關聯與 stack trace 不是完整 method execution tree。
未錄到的步驟會標示為 unknown。目前不自動記錄 handler 內每個 service/repository method。

SQL 預設只顯示操作與資料表，但 exception message、stack trace、自訂 tags 仍可能含敏感資料。

- 接入後跑專案既有測試與 Release build；若 Dockerfile 在 `dotnet publish -c Release --no-restore` 前先跑 `dotnet restore`，請改為 `dotnet restore -p:Configuration=Release` 以避免出現 `CTH001` 警告。
- 實際點 UI，確認新 trace、成功/失敗狀態與編輯器開檔都正常。
- 自動檢查：在 click-to-handler repo 執行 `scripts/test-all.sh`；人工項目見 [manual-checks.md](manual-checks.md)。

## 維護 Release

版本號統一維護在 `Directory.Build.props` 與 `src/web/package.json`（由 `scripts/check-version.sh` 驗證一致）。
推送 `v*` tag 會觸發 `.github/workflows/release.yml`，自動跑完 Linux 與 Windows CI、核對 tag 版本、打包一次、
在設定好 `NUGET_USER` 與 `NPM_TRUSTED=true` 時透過 OIDC trusted publishing 發佈至 nuget.org 與 npmjs.com，並建立
附帶套件檔的 GitHub Release。

可直接複製的 AI 指示在 [ai-prompts.zh-TW.md](ai-prompts.zh-TW.md)。
