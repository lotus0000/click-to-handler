# click-to-handler

**在 React 畫面點一下按鈕，直接看到送出的請求、執行的 ASP.NET Core handler 和資料庫操作。點下去就能在編輯器打開原始碼，或直接問你的 coding agent 為什麼失敗。**

![在範例商店點下「Create Order」後，旁邊顯示請求、endpoint、handler、三次資料庫操作與 handler 原始碼；接著點下「Create Order (out of stock)」，顯示失敗的步驟、例外訊息，以及丟出例外的那一行，游標最後停在「Open in VS Code」上。](docs/images/demo.gif)

[![CI](https://github.com/lotus0000/click-to-handler/actions/workflows/ci.yml/badge.svg)](https://github.com/lotus0000/click-to-handler/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/ClickToHandler.AspNetCore?label=NuGet)](https://www.nuget.org/packages/ClickToHandler.AspNetCore)
[![npm](https://img.shields.io/npm/v/click-to-handler?label=npm)](https://www.npmjs.com/package/click-to-handler)
[![MIT license](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[English](README.md) | 繁體中文

這是一套本機開發工具。你的 Release 版本不會包含它任何一部分。

## 快速開始

你需要 .NET 10 SDK 以上、目標框架為 .NET 10 以上的 Web 專案，以及使用 Vite 6 以上（搭配 Node 20 以上）的前端專案。

**1. 在專案目錄啟動 viewer：**

```bash
dotnet tool install -g ClickToHandler
click-to-handler
```

讓 viewer 保持執行，並開第二個終端機進行後續步驟。不先安裝的話，可以直接執行 `dnx ClickToHandler --yes` 跑一次（`dnx` 內建於 .NET 10 SDK）。

**2. 在 Web 專案加入套件**，僅限 Debug 建置：

```xml
<ItemGroup>
  <PackageReference Include="ClickToHandler.AspNetCore" Version="0.3.0" Condition="'$(Configuration)' == 'Debug'" />
</ItemGroup>
```

（如果你的方案把版本集中寫在 `Directory.Packages.props`，請把 `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.3.0" />` 加在那裡，並拿掉這一行的 `Version`。）

接著在 `Program.cs` 的 `builder.Build()` 之前啟用：

```csharp
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

**3. 到前端專案的目錄，在 Vite 加入 plugin：**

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

接著照常啟動你的專案，打開 <http://127.0.0.1:4318>，在畫面上點點看。如果沒看到資料，請看[使用教學](docs/usage.zh-TW.md#什麼都沒有顯示時)。

前端直接呼叫另一個網址的 API、沒有透過 Vite proxy 嗎？把那個網址寫進設定，兩邊才會接成同一筆：`clickToHandler({ propagateTo: ['https://localhost:7042'] })`。API 的 CORS 設定也要允許 `traceparent` 這個 header。

<details>
<summary>或交給 coding agent 幫你裝</summary>

```text
把 click-to-handler 加進這個專案。請完全照 https://github.com/lotus0000/click-to-handler
的快速開始步驟做，只修改 Web 專案檔（版本集中管理時再加上 Directory.Packages.props）、
Program.cs、Vite 設定，以及 package.json 和它的 lock 檔。接著建置專案、跑測試，
然後啟動 viewer 與應用程式，點一次畫面後告訴我 viewer 顯示了什麼。
```

</details>

## 讓 coding agent 直接讀取

```bash
claude mcp add click-to-handler -- click-to-handler mcp
```

在你的應用程式裡點一下，再直接問它：「我剛才點的那一下為什麼失敗？」它看到的步驟跟你一樣，包含檔案和行號。[Cursor、VS Code 等其他工具的設定方式](docs/coding-agents.md)

## 用範例商店試跑

```bash
git clone https://github.com/lotus0000/click-to-handler
cd click-to-handler
node scripts/demo.mjs
```

需要 .NET 10 SDK、Node 22.12 以上，以及用來跑範例 PostgreSQL 的 Docker。啟動後會印出兩個網址：商店與 viewer。

## 你會看到什麼

| 步驟 | 資料來源 | 額外程式碼 |
|---|---|---|
| 點擊操作 | 瀏覽器 | 不需要 |
| HTTP 請求 | `fetch` 與 `XMLHttpRequest`（含 Axios） | 不需要 |
| Endpoint 與對應 handler 原始碼 | ASP.NET Core（Minimal API 與 controller） | 不需要 |
| 單獨的 handler（不含 binding 與 filter） | controller 自動提供；Minimal API 加 `.WithClickToHandlerSpan()` | [`#if` 裡的一行](docs/integration.md#optional-handler-spans-for-minimal-apis) |
| 資料庫操作 | PostgreSQL（Npgsql）、SQL Server（SqlClient）、MySQL（MySqlConnector），含 EF Core 與 Dapper 底層。SQLite 等其他資料庫要透過 EF Core。[詳細說明](docs/integration.md#which-databases) | 不需要 |
| 呼叫其他服務 | `HttpClient` | 不需要；已經有自己的 OpenTelemetry 時，要在那裡加上 `AddHttpClientInstrumentation()` |
| 例外訊息，並直接打開到丟出例外的那一行 | .NET 的 stack trace | 不需要 |

**不靠猜測。** viewer 只顯示實際錄到的資料，缺少的部分會直接標出來。唯一靠時間推論的連結是：點擊後一秒內發出的請求會歸到那次點擊下，並標記為「linked by timing」。需要精確對應時，改用 [`trackInteraction`](docs/integration.md)。

## 加進專案安全嗎？

- **Release 版本完全不包含它。** 自動化測試會以 Release 版本發佈範例專案，只要殘留任何 click-to-handler 內容就會失敗。如果你的 Dockerfile 把 `dotnet restore` 獨立成一步，請寫 `dotnet restore -p:Configuration=Release`；漏掉時建置會提醒你。
- **資料不會離開你的電腦。** viewer 只監聽 `127.0.0.1`，也不會從網路載入資源。若接上 coding agent，它讀取的資料會送到你使用的模型。
- **不記錄 SQL 原文、參數、header 或 body。** 資料庫操作只顯示像 `UPDATE products` 這樣的摘要。例外訊息與 stack trace 會顯示。
- **每次請求額外負擔低於 0.1 ms**，詳見[效能測試](benchmarks/README.md)。viewer 沒開時，你的應用程式照常運作。
- **可以和你原有的 OpenTelemetry 一起用**，例如 Aspire 專案。你的追蹤紀錄不會改變；如果裡面包含 ASP.NET Core 的請求，viewer 會顯示哪些請求也由你的 sampler 決定。
- **不想用了，很快就能拿掉。** 還原那三處修改，再執行 `npm uninstall click-to-handler` 和 `dotnet tool uninstall -g ClickToHandler`。如果接過 Claude Code，另外執行 `claude mcp remove click-to-handler`。

## 目前還不支援

- 不透過 EF Core 使用的 SQLite、Oracle 等資料庫。PostgreSQL、SQL Server 與 MySQL 不需要 EF Core。
- Handler 內部呼叫的 service 與 repository 方法（但它們執行的資料庫操作和例外都會顯示）。
- 在 Visual Studio 開啟檔案。支援 VS Code、Cursor、Rider、code-server 及其他以 VS Code 為基礎的編輯器（透過 `--editor <command>`）；其他編輯器可用「Copy path:line」。
- .NET 9 和更早的版本。

[查看所有已知限制](docs/limitations.md)

## 什麼情境用哪套工具？

| 你想要 | 建議工具 |
|---|---|
| 從畫面元素打開對應的 React 元件 | [click-to-component](https://github.com/ericclemmons/click-to-component)、[LocatorJS](https://github.com/infi-pc/locatorjs) |
| 跨多個服務追蹤請求鏈 | [Aspire dashboard](https://aspire.dev/dashboard/standalone/)、[Jaeger](https://www.jaegertracing.io/) |
| 直接在頁面上看 SQL 原文與耗時 | [MiniProfiler](https://github.com/MiniProfiler/dotnet) |
| 從畫面點擊一路追到執行的後端程式碼 | click-to-handler |

## 更多文件

[使用教學](docs/usage.zh-TW.md) · [整合細節](docs/integration.md) · [Coding agents](docs/coding-agents.md) · [AI Prompts](docs/ai-prompts.zh-TW.md) · [參與貢獻](CONTRIBUTING.md) · [MIT 授權](LICENSE)
