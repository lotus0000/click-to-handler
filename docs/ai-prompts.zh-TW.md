# 給 coding agent 的 click-to-handler prompts

[English version](ai-prompts.en.md)

複製下面的 prompt，把 `<...>` 換成你的實際內容。想讓 coding agent 透過 `click-to-handler mcp` 直接讀取錄下的步驟，請看 [coding-agents.md](coding-agents.md)。

## Prompt 1：把 click-to-handler 加進現有專案

```text
把 click-to-handler 加進這個專案。請完全照
https://github.com/lotus0000/click-to-handler 的快速開始步驟做，只修改
Web 專案檔、Program.cs 和 Vite 設定。
只在 Debug 與 Development 啟用，Release 建置不能殘留任何 click-to-handler。
不要修改業務程式碼或不相關的檔案。
保留專案原有的 OpenTelemetry、權限與驗證設定。
若專案已經接過，只補缺漏，不要重複加入設定。
建置專案（含 Debug 與 Release）、跑測試，並啟動 viewer 與應用程式。
點一次畫面後告訴我 viewer 顯示了什麼。
分開回報自動測試結果與仍需人工確認的項目。
未經同意不要 push、merge 或部署。
```

## Prompt 2：用錄下的執行步驟找 bug

```text
請調查這個專案中的 <問題描述>。
重現步驟：<操作步驟>；預期結果：<預期行為>；實際結果：<實際結果>。
請透過 click-to-handler mcp 讀取最新的 trace（若未連接 MCP，請根據這份
資料調查：<去識別化的 trace、錯誤訊息或截圖>）。
只把實際錄到的 span 當成執行證據；區分 routing metadata、heuristic 連結與
stack trace，沒錄到的方法標示為 unknown，不要自行推論。
每個結論都要對應到實際 span 或程式碼路徑，並列出尚未驗證的假設。
先重現並確認根因再做最小修復，補上測試並維持 Release 隔離。
不要把原始 trace、header、SQL 或 token 外傳到外部服務。
最後用繁體中文回報：根因、證據、修改內容、測試結果與仍需人工確認的項目。
```

## Prompt 3：驗證並發佈新版本

```text
請驗證 click-to-handler <版本> 並為 <owner>/click-to-handler 發佈新版本。
先檢查 git 狀態、套件版本與 remote，發現任何機密或私有資料立刻停下。
執行 scripts/test-all.sh，並如實回報 docs/manual-checks.md 中仍需人工確認的項目。
打包 NuGet 與 npm 套件，確認所有版本號都與 <版本> 一致。
不要覆蓋已存在的 tag 或 release，tag 必須指向完成驗證的那個 commit。
發佈後檢查 tag、commit 與發佈出去的套件內容。
```
