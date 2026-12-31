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

需求：
- 你的 ASP.NET Core Web 專案目標框架必須為 **.NET 10 以上**，並安裝 .NET 10 SDK（或更新版本；CLI 工具支援 major roll-forward）。
- 前端需使用 Node 20+ 與 Vite 6+（範例商店另需 Node 22.12 以上，以及用來跑 PostgreSQL 的 Docker）。
- 安裝套件不會自動啟動任何背景服務。

若需要離線或本機打包版本，可從 GitHub Release 下載 `.nupkg` / `.tgz`，或在 repo 內執行 `scripts/pack-local.sh`。

## 先跑範例

```bash
node scripts/demo.mjs
```

開啟終端列出的 app 與 viewer 網址，點 **Create Order**，再在 viewer 查看 interaction、HTTP、endpoint/handler 和資料庫操作。
選取 handler 查看原始碼，使用 **Open in …** 在編輯器開檔。點 out-of-stock 按鈕觀察失敗請求。按 Ctrl+C 停止範例。

遠端 code-server：

```bash
CLICK_TO_HANDLER_PUBLIC_BASE=https://code.example.com/absproxy scripts/demo.sh
```

將範例網域換成實際的 code-server 位址；必須保留登入保護，不要公開 collector。

## 接入自己的專案

你的 Web 專案目標框架必須為 .NET 10 以上。完整選項見 [integration.md](integration.md)。

1. 在應用程式資料夾安裝並啟動 viewer：

   ```bash
   dotnet tool install -g ClickToHandler
   click-to-handler
   ```

   讓 viewer 保持執行，並開第二個終端機進行後續步驟。若不想先安裝，可直接執行 `dnx ClickToHandler --yes` 跑一次（`dnx` 內建於 .NET 10 SDK）。

2. 後端：在 `.csproj` 加入僅限 Debug 的套件參考，並在 `Program.cs` 的 `builder.Build()` 之前呼叫 `builder.AddClickToHandler()`：

   ```xml
   <ItemGroup>
     <PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
   </ItemGroup>
   ```

   如果你的方案把版本集中寫在 `Directory.Packages.props`，請把 `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.2.0" />`
   加在那裡，並拿掉上面那一行的 `Version`。

   ```csharp
   #if CLICK_TO_HANDLER
   builder.AddClickToHandler();
   #endif
   ```

3. 前端（Vite）：到前端專案的目錄安裝套件，並在 `vite.config.ts` 加入 `clickToHandler()` 外掛：

   ```bash
   npm install -D click-to-handler
   ```

   ```ts
   import react from '@vitejs/plugin-react'
   import { clickToHandler } from 'click-to-handler/vite'
   import { defineConfig } from 'vite'

   export default defineConfig({ plugins: [react(), clickToHandler()] })
   ```

   一般的 `fetch` 與 `XMLHttpRequest`（包含未額外設定的 Axios 實例）都會自動依時間關聯到點擊，不需額外程式碼；
   只有在使用 `trackInteraction` 搭配 `ix.axiosConfig()` 做精確關聯時才需要呼叫 `instrumentAxios`。

4. 正常啟動後端 API 與 Vite 開發伺服器，開啟終端印出的 viewer 網址（預設 `http://127.0.0.1:4318/`）並點擊畫面即可。

工具若已安裝過，更新請使用 `dotnet tool update -g ClickToHandler`。想讓 coding agent 透過 MCP 讀取同一份 trace，請看 [coding-agents.md](coding-agents.md)。

## 在編輯器開啟檔案

預設（`--editor auto`）會依序在 `PATH` 上尋找 `code-server`、`code`（VS Code）、`cursor` 與 `rider`。
`--editor` 也支援傳入 `code-server`、`vscode`、`cursor`、`rider`、`none`，或是其他以 VS Code 為基礎的編輯器指令名稱（例如 `codium`）。
除了 `rider` 使用 `--line line file` 之外，其餘編輯器都會以 `-r -g file:line` 開啟檔案。

## 什麼都沒有顯示時

- **建置時出現 NU1008：** 你的方案把套件版本集中寫在 `Directory.Packages.props`。請在那裡加上 `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.2.0" />`，並拿掉 `.csproj` 那一行的 `Version`。
- **viewer / collector 尚未啟動：** 開不了 viewer 頁面，且 Vite 終端會印出一行提示找不到 collector。請到應用程式資料夾執行 `click-to-handler`。
- **應用程式以 Release 版本或非 Development 模式執行：** Release 版本不會編譯進 click-to-handler，且預設僅在 Development 啟用，因此看不到後端 span。請改用 Debug 並設 `ASPNETCORE_ENVIRONMENT=Development`（或在 Debug 設定 `ClickToHandler:Enabled=true`）。
- **4318 連接埠已被占用：** `click-to-handler` 會以結束碼 2 退出；如果占用的是另一個 viewer，也會說明。請改用 `--urls http://127.0.0.1:<port>` 啟動，並同步設定後端的 `ClickToHandler:Endpoint` 與前端的 `CLICK_TO_HANDLER_COLLECTOR`（或 Vite 外掛的 `collector` 選項）。
- **應用程式本身已有 OpenTelemetry sampler：** 啟動時會印出一行說明，viewer 的 **Explain -> Visibility** 也會標示，而且只會出現被取樣的請求。在 Development 改用 `AlwaysOnSampler` 即可看到每個請求。
- **少了某個資料庫操作：** SQLite、Oracle 等資料庫只有透過 EF Core 才會被記錄。PostgreSQL、SQL Server 與 MySQL 不需要 EF Core。詳見 [Which databases](integration.md#which-databases)。
- **請求在點擊超過 1 秒後才發出：** 請求會顯示在「No interaction」而非該次點擊底下。請調高 `clickToHandler({ windowMs })` 或用 `trackInteraction` 包住流程。
- **前端呼叫的 API 在另一個 origin：** 點擊和請求是一筆，API 的步驟是另一筆。請透過 Vite proxy 轉送 API，或用 `clickToHandler({ propagateTo: ['https://localhost:7042'] })` 接成同一筆；此時 API 的 CORS 設定要允許 `traceparent` header（`AllowAnyHeader()` 就可以）。沒有設定 `propagateTo` 時，送往其他電腦的請求不會被記錄。

## 怎麼判讀、驗收

只能把實際 recorded span 當作執行證據；routing metadata、靠時間接上的連結與 stack trace 不是完整 method execution tree。
未錄到的步驟會標示為 unknown。目前不自動記錄 handler 內每個 service/repository method。

SQL 預設只顯示操作與資料表，但 exception message、stack trace、自訂 tags 仍可能含敏感資料。

- 接入後跑專案既有測試與 Release 版本建置；若 Dockerfile 在 `dotnet publish -c Release --no-restore` 前先跑 `dotnet restore`，請改為 `dotnet restore -p:Configuration=Release` 以避免出現 `CTH001` 警告。
- 實際點 UI，確認新 trace、成功/失敗狀態與編輯器開檔都正常。
- 自動檢查：在 click-to-handler repo 執行 `scripts/test-all.sh`；人工項目見 [manual-checks.md](manual-checks.md)。

## 移除

還原那三處修改（套件那一行、`#if CLICK_TO_HANDLER` 區塊、Vite 外掛），再執行：

```bash
npm uninstall click-to-handler
dotnet tool uninstall -g ClickToHandler
```

如果接過 coding agent，也要從那邊移除，例如 `claude mcp remove click-to-handler`。

## 維護 Release

版本號統一維護在 `Directory.Build.props`、`src/web/package.json` 與 `src/ClickToHandler.Collector/.mcp/server.json`（由 `scripts/check-version.sh` 驗證一致）。
推送 `v*` tag 會觸發 `.github/workflows/release.yml`，自動跑完 Linux 與 Windows CI、核對 tag 版本、打包一次、
在設定好 `NUGET_USER` 與 `NPM_TRUSTED=true` 時透過 OIDC trusted publishing 發佈至 nuget.org 與 npmjs.com，並建立
附帶套件檔的 GitHub Release。

可直接複製的 AI 指示在 [ai-prompts.zh-TW.md](ai-prompts.zh-TW.md)。
