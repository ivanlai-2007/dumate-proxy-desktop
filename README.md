# DuMate Proxy Desktop

把 DuMate 桌面版接到同一台電腦上的 OpenAI-compatible 客戶端。Windows 版提供圖形控制面板和系統匣，macOS 版可用捷徑或終端機啟動。

### 有帮助欢迎点个Star！

[下載 Windows 圖形版](https://github.com/ivanlai-2007/dumate-proxy-desktop/releases/latest) · [v1.0.5 發行說明](https://github.com/ivanlai-2007/dumate-proxy-desktop/releases/tag/v1.0.5)

[English guide](windows/Start%20Here.txt) · [简体中文说明](windows/开始使用.txt) · [繁體中文說明](windows/開始使用.txt)

![Windows 控制面板，顯示代理狀態、本機連線設定與啟停按鈕](docs/windows-preview.png)

## v1.0.5

Windows 面板可檢查 GitHub 正式版並在確認後安裝更新。檢查、下載和安裝提示提供英文、簡體中文和繁體中文。

## v1.0.4

- 客戶端在等待回覆或接收 SSE 時斷線，代理會取消與 DuMate 桌面閘道之間的請求。報表把取消與上游逾時分開記錄。
- Windows 面板提供英文、簡體中文和繁體中文的「複製診斷」與「模型分析」。
- macOS 和 Windows 都會記錄本機模型用量。報表依模型比較請求量、效能、錯誤和上游回報的 Token。

## Windows 10／11 x64

1. 安裝 DuMate 桌面版，登入自己的帳號。校園版請使用校方提供的安裝方式。
2. 到 Releases 下載 ZIP 並完整解壓，再雙擊 **DuMate Proxy.exe**。
3. 等畫面顯示「代理已就緒」。在同一台電腦的 AI 客戶端選 **OpenAI Compatible** 和 **Chat Completions**，用面板上的按鈕複製網址、模型名及 API Key。

按右上角 **×** 會收進工作列的系統匣，代理會繼續運行。點右下角藍色圖示可回到面板，按 **停止代理** 即可停止。也可對圖示按右鍵停止，或選 **結束工具** 同時停止代理並離開。Windows 包內附 Node.js。控制面板依 Windows 顯示語言選擇預設介面，也可切換英文、簡體中文與繁體中文。

### Windows 更新

在 Windows 面板按 **檢查更新**。若 GitHub 有更新的正式版本，畫面會列出目前版本和最新版本。確認後，程式會下載 Windows x64 ZIP、比對 GitHub 回報的 SHA-256，再重新開啟面板。代理只在切換版本時短暫中斷。

從 v1.0.4 或更早版本升級，請先手動下載並完整解壓 v1.0.5。v1.0.5 起可沿用同一個 `DuMate Proxy.exe` 或捷徑啟動。更新的版本放在 `%LOCALAPPDATA%\DuMate Proxy Desktop\updates`，已保存的 API Key、介面語言及請求紀錄繼續使用。

### Windows 啟動問題

「啟動失敗」下方會顯示診斷代碼。按 **複製診斷** 可複製目前介面語言的版本、代理狀態、錯誤代碼及最近 8 筆請求的摘要。摘要包含模型、請求 ID、HTTP 狀態、結果和耗時，沒有金鑰、登入憑證、提示詞或回覆。

| 診斷代碼 | 處理方式 |
| --- | --- |
| DESKTOP_LOGIN、DESKTOP_CONFIG、DESKTOP_OFFLINE | 保持 DuMate 開啟並登入，在 DuMate 內試一次對話，再按「啟動代理」。 |
| DESKTOP_GATEWAY | 目前的 DuMate 版本沒有提供代理可用的本機閘道格式。回報時附上 DuMate 版本。 |
| KEY_STORAGE 開頭 | 命令列模式無法讀寫金鑰。Windows 圖形版可使用替代資料夾或 Windows 認證管理員。 |
| KEY_FORMAT | 停止代理，將舊的金鑰檔改名備份，再啟動產生新金鑰。 |
| PORT_IN_USE | 8787 上有其他服務。停止原本的命令列代理後再試。 |
| PORT_DENIED | Windows 拒絕監聽 8787。即使沒有程式占用，該端口也可能被系統保留。 |

GitHub 提供的 Windows 控制面板目前沒有 Authenticode 發行者簽章，SmartScreen 可能顯示「未知發行者」。Release 頁列出 ZIP 的 SHA-256，可核對下載完整性。正式發行者信任需透過受信任的程式碼簽章或 Microsoft Store 審核流程。若使用校方管理的電腦，請依校方安裝政策處理。[Microsoft SmartScreen 說明](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation)

## macOS

安裝 DuMate、登入自己的帳號，並安裝 Node.js 22 或以上版本。下載 Releases 頁面的 Source code ZIP 並解壓，或 clone 這個 repo。[Node.js 官方下載](https://nodejs.org/en/download)

雙擊專案裡的 [macOS 啟動捷徑](macos/Start%20DuMate%20Proxy.command)，也可以在專案根目錄執行：

```sh
node start-proxy.mjs --console
```

終端機會顯示 API 位址、金鑰位置和目前的預設模型。要停止代理，在同一視窗按 **Control+C**。更新時先停止舊版代理，再以同一個 macOS 帳號啟動新版。使用同一個本機金鑰檔即可保留客戶端設定。

若已經搭配 Cloudflare Tunnel，更新後可用已設定的客戶端測試公網 `/v1/models` 與串流聊天。用同一個 Bearer API Key 驗證 `/healthz` 的 `login` 為 `ok`。未帶金鑰的請求應回 HTTP 401。

## 客戶端設定

| 欄位 | 填寫內容 |
| --- | --- |
| Base URL | `http://127.0.0.1:8787/v1` |
| API 類型 | Chat Completions |
| 端口 | `8787`，只監聽本機 `127.0.0.1` |
| Model | 使用面板或終端機顯示的名稱，也可從 `/v1/models` 讀取 |
| API Key | 第一次啟動時自動產生。Windows 可在面板複製，macOS 可依終端機顯示的位置開啟檔案 |

Windows 優先把金鑰放在 `%LOCALAPPDATA%\DuMate Proxy\api-key.txt`。macOS 金鑰放在 `~/Library/Application Support/DuMate Proxy Desktop/api-key.txt`。重設時先停代理，把原金鑰檔改名備份，再啟動產生新的金鑰。

Windows 原位置不可用時，面板會嘗試 `%LOCALAPPDATA%\DuMate Proxy Desktop\api-key.txt`。兩個位置都無法使用時，改存 Windows 認證管理員，項目名稱為 `DuMateProxyDesktop.LocalApiKey`。同一台電腦和同一 Windows 帳號重新開啟後會沿用。若三個位置均不可用，面板才會提供本次執行的金鑰。

可用的主要端點是 `GET /healthz`、`GET /v1/models` 和 `POST /v1/chat/completions`。聊天可用 `stream: true` 取得 SSE 串流。各端點用同一組本機 API Key。

## 模型用量分析

Windows 面板點 **模型分析**，用預設瀏覽器開啟本機報表。macOS 可在專案根目錄執行 `node analytics/report.mjs`。報表是當下的快照，重新開啟即可查看新的資料。可依時間及 JSON／SSE 篩選，並點模型查看明細。比較圖可按請求量、已回報 Token、P95 延遲、輸出速度或錯誤率排序。首段輸出以串流第一次收到可見文字為準，輸出速度用整輪耗時和上游回報的輸出 Token 計算。

代理最多保留最近 500 筆已辨識模型的聊天請求。客戶端中途斷線會取消上游請求，並獨立計為取消。Token 統計使用上游回報的 `usage`，沒有回報時顯示「—」。跨模型比較時可先看用量樣本欄，確認有多少請求提供了計數。若上游支援，可在 SSE 請求加入 `"stream_options": {"include_usage": true}` 取得用量。快取是輸入的一部分，推理是輸出的一部分，已包含在總量內。報表不估算費用。資料記錄在主要本機資料夾內，檔名為 `usage-history.json`。Windows 使用 `%LOCALAPPDATA%\DuMate Proxy`，macOS 使用 `~/Library/Application Support/DuMate Proxy Desktop`。資料夾無法寫入時，這次執行的紀錄只保存在記憶體中。

## 使用範圍

- DuMate 需要保持開啟、登入，帳號的模型可用性和額度仍適用。Windows 圖形版已以模擬桌面閘道驗證；實際校園帳號的 Windows 相容性依該版 DuMate 為準。
- 目前的轉接方式需要 DuMate 產生 `QianfanPersonalQuota` 模型設定，以及位於 `127.0.0.1` 的桌面閘道。切換 DuMate 帳號後，請重啟代理以載入新模型清單。
- 基本部署只供同一台電腦使用。自行搭配 Cloudflare Tunnel 時，請先在本機確認 Bearer API Key 驗證，再把自己的子網域指向 `http://127.0.0.1:8787`。代理仍應保留在 loopback 上。[Cloudflare Tunnel 設定文件](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/do-more-with-tunnels/local-management/configuration-file/)

## 從原始碼建置

核心沒有 npm 依賴。執行 `npm run check` 可檢查語法，`npm test` 可驗證取消和用量記錄。

Windows 圖形版使用 WinForms。建置機需有 Windows x64、內建 .NET Framework 4.x，以及允許執行本機建置腳本的 PowerShell。在專案根目錄執行下列指令。

```powershell
.\windows\build.ps1
```

腳本驗證官方 Node.js ZIP 的 SHA-256、編譯圖形介面，並把可攜包放到 `dist/`。若已經下載該版本的 Node.js ZIP，可用 `-NodeArchive` 指定其路徑。

## 授權

本專案原創程式使用 [MIT 授權](LICENSE)，版權聲明見 [NOTICE](NOTICE)。上游代理保留 [原有的 MIT 授權](app/LICENSE)，Windows 可攜包也附上 Node.js 授權。[第三方授權與來源](THIRD_PARTY_NOTICES.md)
