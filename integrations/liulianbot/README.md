# LiuLianBot 的 ToolBox 整合

官方 LiuLianBot 的標準執行檔已內建桌面 API。Bot 登入 Discord 時，會一併註冊 `/toolbox link`、`unlink`、`alarm`、`contact`、`message` 及 `receipt`。在 Discord 的 `/help` 選擇 `command: toolbox` 可查看各項用法。[官方 Bot](https://github.com/LiuLianMagicBox/LiuLianBot) · [指令參考](https://github.com/LiuLianMagicBox/LiuLianBot/blob/master/discord-part/tools/interaction_args.md)

## 建置與更新

在包含 ToolBox MySQL 支援的官方 LiuLianBot checkout 執行以下指令，檢查新執行檔包含的子指令。按原有部署方式更新及重啟 Bot，讓它登入 Discord 並同步指令。[正式服務更新](https://github.com/LiuLianMagicBox/LiuLianBot/blob/master/deploy/systemd/README.md#upgrade-or-roll-back)

```sh
bash start.sh build
./build/liulianbot commands
```

在 LiuLianToolBox 儲存庫亦可執行 `python3 integrations/liulianbot/build.py ../LiuLianBot`，將 Bot checkout 路徑換成實際位置。建置工具匯出該 checkout 的 Git `HEAD`，輸出 `artifacts/liulianbot-toolbox`。遇到舊版 Bot（例如 `d565e488`）時會套用相容擴充，該版本需要明確設定 `LIULIAN_TOOLBOX_CONFIG` 才會註冊指令。

升級留言箱時請先更新及重啟 Bot，再更新桌面端。舊 Bot 不支援收件地址驗證，亦不會限制原有 DM 路線。正式 Bot 的建置使用 Bot checkout 內的實作；單獨更新 ToolBox 不會更新正在運行的服務。

## 官方服務主機設定

1. 標準 Bot 預設在 `127.0.0.1:48750` 提供桌面 API。裝置、配對、鬧鐘、使用者設定、留言回條及閒置通知紀錄保存在 `toolbox_state`，沿用 Bot 的 `shared/database/config.json` 和 MySQL 連線。Hytron 使用 LiuLianBot 與 LiuLianWEB 共用的 MySQL 服務；不用新增資料庫帳戶或對外開放連接埠。
2. 升級前先備份 MySQL 和舊狀態檔。首次啟動時，Bot 會建立資料表並匯入舊狀態；已有 MySQL 紀錄便不再讀寫舊檔。`stateFile` 只用作匯入，自訂相對路徑以設定檔所在目錄為準。請讓 Bot 帳戶能建立及讀寫資料表；資料庫不可用時不會回退至檔案。還原舊版前，須先處理切換後寫入 MySQL 的變更。
3. 如需自訂監聽或權限，可建立 `discord-part/toolbox.json`，或以 `LIULIAN_TOOLBOX_CONFIG` 指向私人設定檔。首次加入設定檔或更改監聽埠後請重啟 Bot。[完整設定範例](config.example.json)
4. 在 `users` 以 Discord 使用者 ID 分別授予 `idle` 和 `mailbox`。毋須填寫使用者的電郵地址；獲授權使用者自行在桌面「留言箱設定」輸入 `@liulian.dev` 地址，並到 [LiuLian 郵件服務](https://mail.ttvliulian.com/) 收取驗證碼。電郵和 DM 路線均須驗證，舊的管理員電郵設定不會自動遷移。Bot 在設定、聯絡及留言時重新讀取權限。

桌面程式固定使用 `https://www.liulian.dev/toolbox/v1/`。官方反向代理將桌面請求轉送至 Bot 的 `/v1/`，保留 `Authorization` 標頭，並讓請求可等待至少 25 秒。使用者在桌面只需輸入官方 Discord Bot 發出的連結碼。用戶端約每兩秒同步，服務在十五秒未收到同步後會將該電腦視為離線。

## MailServer

Bot 使用驗證憑證的 SMTPS 向 MailServer 提交郵件，預設使用 465 埠。設定 `smtp.host`、寄件地址 `from`、登入帳戶 `username` 及接收 DM 中轉的專用信箱 `relayInbox`。SMTP 密碼由 Bot 的環境變數 `LIULIAN_TOOLBOX_SMTP_PASSWORD` 提供。寄件地址須獲 MailServer 准許使用。

- **電郵**寄往該 Discord 帳戶在「留言箱設定」已驗證的 `@liulian.dev` 地址。SMTP 接受後回條顯示已排入佇列。如果伺服器提供 DSN，Bot 會要求成功、延遲及失敗通知。請讓寄往信封寄件人 `from` 的 DSN 進入下方的專用信箱。收到相符的投遞通知後會更新回條。未提供終端通知的郵件只顯示最後已知狀態。[SMTP DSN](https://datatracker.ietf.org/doc/html/rfc3461) [投遞報告格式](https://datatracker.ietf.org/doc/html/rfc3464)
- **Discord 私訊**先寄往 `relayInbox`。MailServer 收到郵件後，轉送程式才會將原文及該封郵件的專用憑據交回 Bot。Bot 核對原文、對應收件人及當前留言箱權限，再發送 DM。已確認的重複回條會回覆成功。Discord 結果不明時會保留待核實狀態以供追查。

在可存取專用信箱的主機提供 `TOOLBOX_IMAP_HOST`、`TOOLBOX_IMAP_USER`、`TOOLBOX_IMAP_PASSWORD` 及 `TOOLBOX_URL`，然後定期執行轉送程式。`TOOLBOX_URL` 指向可存取 `/v1/mail/received` 及 `/v1/mail/status` 的內部 HTTPS 入口。這兩條路徑只供郵件轉送使用。轉送程式透過 IMAPS 993 讀取未讀郵件，Bot 確認後才標為已讀。可使用相同的專用信箱接收 DM 中轉與 DSN。SMTP 密碼、IMAP 密碼及真實收件地址均應放在部署環境。

私訊留言的附件會經 SMTP 以 MIME 檔案轉送；Discord 收件亦會收到原檔。每則最多 10 個檔案，每檔 10 MiB、合計 16 MiB。超出大小限制時，Bot 會標明改用可能過期的 Discord 下載連結。部署附件支援時要一併更新 `forward_mail.py`，並只在內部 `/v1/mail/received` 回呼入口允許 22 MiB 的請求；其他路徑毋須提高上限。

```sh
python3 integrations/mailserver/forward_mail.py
```

## 整合測試

在 Linux 或 macOS 安裝 Go 的 race detector 所需 C 編譯器後，可在根目錄執行以下命令。

```sh
python3 integrations/liulianbot/build.py ../LiuLianBot --test --dotnet dotnet
```

測試使用本機 Discord 回應、臨時 SMTP 服務、真正的 Go HTTP 處理流程及 MySQL。執行 `--test` 前，將 `LIULIANBOT_TEST_MYSQL` 設為 Go MySQL DSN，指向容許建立和刪除臨時 schema 的專用測試實例（不要使用正式資料庫），例如 `test:password@tcp(127.0.0.1:3306)/`。
