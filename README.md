# LiuLianToolBox

LiuLianToolBox 是兩部 Windows 電腦使用的 Discord 桌面工具。兩端各執行一個用戶端，只透過官方 LiuLianBot 服務配對。首頁顯示兩部電腦的連線、語音頻道和最近一次動作。介面預設為繁體中文，可在本機設定切換至簡體中文或英文。

![首頁顯示兩部測試電腦的連線狀態、Discord 語音頻道及遠端啟動結果](docs/images/desktop-home.png)

## Windows 安裝及背景執行

1. 從[官方穩定版](https://github.com/LiuLianMagicBox/LiuLianToolBox/releases/latest)下載 `LiuLianToolBox-Setup-x64.exe`，在兩部電腦各自安裝，毋須管理員權限。未發佈穩定版的建置仍可從 [Windows installer 工作流程](https://github.com/LiuLianMagicBox/LiuLianToolBox/actions/workflows/windows-installer.yml)下載 ZIP。
2. 安裝時有兩個獨立選項：**開始功能表**捷徑供手動開啟（預設開啟）；**啟動資料夾（Startup）**捷徑會在登入 Windows 時於背景啟動（預設關閉）。日後可重新執行安裝程式更改選項。
3. 按視窗的 **×** 後，ToolBox 會收起至時鐘旁的通知區。在電腦開啟及帳戶登入期間，同步、鬧鐘及已授權的遠端動作會繼續執行。按兩下通知區圖示，或再從開始功能表開啟 ToolBox，即可返回同一個視窗。
4. 要停止背景執行，在通知區圖示按右鍵選「結束 ToolBox」。手動更換版本或移除前亦請先結束程式。可從 Windows「設定」的「已安裝的應用程式」移除 ToolBox。重新安裝會沿用本機設定及裝置連結。

### 自動更新

由 0.4.0 起，ToolBox 啟動時及其後每六小時會檢查官方 GitHub Releases，即使收起至通知區亦會檢查。發現較新的穩定版時，可在「軟體資訊」確認更新。ToolBox 會核對安裝檔的 SHA-256 才啟動安裝程式，不會因發現新版而自行中斷鬧鐘或同步。舊版沒有更新檢查，首次升級需手動執行安裝程式。

## 桌面介面

- 首次開啟時，從首頁按「連結此電腦」設定 LiuLianBot，再按「設定配對」。配對電腦上線並提供可用程式後，即可在首頁選擇程式並啟動。「最近一次動作」會顯示結果及時間。
- 在「本機設定」的「裝置與外觀」可選擇「跟隨 Windows」、「淺色」或「深色」，按右上角「儲存」即時套用。預設會跟隨 Windows，升級後亦會保留原有裝置設定。
- 視窗較窄時，側邊選單會收起成圖示。將滑鼠移至圖示可查看頁面名稱，亦可用 Tab 和 Enter 操作。

## 建置 Windows 安裝程式

在 Windows 安裝 .NET 10 SDK 及 64 位元 Inno Setup 7，然後在儲存庫根目錄執行以下 PowerShell 指令。安裝程式會包含 .NET 執行階段。[Inno Setup 官方下載](https://jrsoftware.org/inno-setup/downloads)

```powershell
dotnet build LiuLianToolBox.slnx -c Release
dotnet publish src/ToolBox.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o artifacts/win-x64
& "$env:ProgramFiles\Inno Setup 7\ISCC.exe" installer\LiuLianToolBox.iss
```

輸出為 `artifacts/installer/LiuLianToolBox-Setup-x64.exe`。開發時可在 Windows 使用 `dotnet run --project src/ToolBox.Desktop`，或加上 `-- --background` 測試背景啟動。官方 LiuLianBot 已內建桌面 API。在 Discord 的 `/help` 選擇 `command: toolbox` 可查看六個子指令。[Bot 建置及主機設定](integrations/liulianbot/README.md)

發佈新版本時，更新 `Directory.Build.props` 的 `Version`（`X.Y.Z`）並推送至 `main`，毋須手動建立標籤。Windows 工作流程只在建置、測試、安裝驗證和成品版本核對全部通過後，才會為該提交建立 `vX.Y.Z` 標籤及 GitHub Release，並附上已驗證的安裝程式。相同版本不會覆寫；PR 和其他分支只提供建置產物。

## 配對與雙 PC 動作

1. 在每部電腦的「本機設定」填寫容易辨認的名稱並儲存。在 Discord 選擇官方 **LiuLian** 機器人的 `/toolbox link`，將連結碼貼到該機的「Discord 機器人設定」，按「連結此電腦」。每部電腦各用一個連結碼。程式會自動連到 `https://www.liulian.dev/toolbox`。
2. 在 A 的「遠端電腦設定」按「產生配對碼」，用「複製配對碼」把代碼交給 B。B 在相同頁面輸入後按「配對」。連結碼及配對碼均只可使用一次，五分鐘後失效。首頁會顯示另一部電腦。
3. 如要由 PC2 啟動 PC1 的程式，在 PC1 的「本機設定」新增允許開啟的 `.exe`。新增或移除程式會即時儲存，毋須再按頁首的「儲存」。兩機在線並同步後，PC2 可在**首頁 → 遠端啟動**選擇程式並按「啟動」；程式在 PC1 執行。PC1 會核對配對及本機清單，不接受 PC2 提供的執行檔路徑。
4. 如要 PC2 跟隨 PC1，先用**兩個不同的 Discord 帳戶**連結兩機。開啟 PC2 的 Discord 桌面版，登入與 PC2 連結的帳戶；到 ToolBox「遠端電腦設定」開啟語音跟隨，授權自動加入及移動，再在 Discord 確認授權。PC1 加入 LiuLianBot 可見的語音頻道後，PC2 會透過本機 Discord 加入；如已在另一個頻道，會按已給予的同意移入。只想收提示則不要授權自動加入，仍可從首頁手動開啟頻道。
5. 如要在同頻道分享，在「遠端電腦設定」啟用分享提示並選擇負責分享的電腦，再在該機的「本機設定」選取螢幕、視窗或網路攝影機。新接上的攝影機可按「重新整理」載入。兩端上線且 Bot 確認兩個帳戶位於同一頻道後，所選電腦才會提示在 Discord 選取該來源並按 **Go Live**。分享攝影機時，在 Discord 桌面版的分享來源中選取對應的擷取裝置；ToolBox 不會開啟攝影機。原定來源不再可用時，用戶端會提示重新選取。[Discord 畫面分享操作](https://support.discord.com/hc/en-us/articles/360040816151-Go-Live-and-Screen-Share)

**自動加入的前提：** 先更新並重啟 LiuLianBot，讓 PC2 可核對本機 Discord 帳戶。應用程式 `600238004342226954` 需要 Discord 核准 RPC，或跟隨端帳戶在該應用的測試名單內；Bot 的已驗證標記並不等於 RPC 權限。PC2 亦必須有權加入目標頻道。ToolBox 使用 PKCE，不需要用戶輸入 client secret 或 Discord token；它不會將開啟頻道連結當作已接通。[Discord RPC：授權與語音選擇](https://docs.discord.com/developers/topics/rpc#selectvoicechannel) · [OAuth2 與 PKCE](https://docs.discord.com/developers/topics/oauth2)

設定和待響鬧鐘儲存在 `%LOCALAPPDATA%\LiuLianToolBox\settings.json`。裝置憑證以目前 Windows 使用者的 DPAPI 加密。電腦向 Bot 發出連線，兩部 PC 均毋須開放入站連接埠。要更換配對電腦，可在遠端設定解除配對。要撤銷遺失電腦的授權，可在 Discord 執行 `/toolbox unlink pc:<裝置 ID>`。

由舊版升級時，已連到同一官方網址的電腦會保留授權。曾使用其他網址或缺少服務記錄的電腦，需要向官方 Bot 重新取碼。舊服務的憑證、待響鬧鐘及動作記錄會從本機清除，裝置名稱、語言、外觀、應用程式清單和語音分享偏好會保留。

### 透過 Vencord 自動開始 Go Live（Windows）

只在**負責分享的電腦**安裝。需要 ToolBox `v0.4.5` 或以上版本及從原始碼建置的 Vencord；ToolBox 安裝程式不會安裝此外掛。這不是 Discord 官方 RPC 功能。

1. **`v0.4.6` 或以上：** 先安裝 Git for Windows、Node 和 pnpm，在「本機設定」按「設定 Vencord 外掛」，或首次啟用自動分享並儲存。確認後，ToolBox 會下載或沿用 `%LOCALAPPDATA%\LiuLianToolBox\Vencord`、放入外掛、安裝依賴並建置。驗證成功後才會另外詢問是否執行 `pnpm inject`；選「否」會保留建置，稍後可在同一資料夾執行此指令。
   在支援自動安裝工具的建置中，ToolBox 會先列出缺少的 Git、Node.js LTS 或 pnpm，經你同意後使用 Windows 套件管理員（`winget`）安裝。已有的工具不會被升級；安裝後會重新檢查 PATH 才繼續。若沒有 `winget`，請安裝「應用程式安裝程式」（App Installer）或手動安裝工具。此功能不包含在 `v0.4.6`。
2. 完全退出並重開 Discord，在「設定 → Vencord → Plugins」啟用 **LiuLianAutoShare**，依提示重新啟動 Discord。然後在 ToolBox 的「本機設定」選取分享來源、啟用 Vencord 自動分享並儲存；在「遠端電腦設定」指定這部電腦負責分享。
3. 兩個帳戶進入同一個伺服器語音頻道時，外掛才會嘗試以指定帳戶及來源開播。請先在私人測試頻道確認對方看到正確畫面。外掛無法辨認來源時，請使用原有的手動分享提示。要結束已開始的直播，請在 Discord 按「停止直播」；關閉 ToolBox 的自動分享可阻止日後自動開播。

**找不到外掛？** 在 Vencord → Plugins 把篩選設為 **All** 並清除標籤。在 Vencord 原始碼根目錄用 PowerShell 執行 `Select-String -Path .\dist\renderer.js -SimpleMatch 'LiuLianAutoShare.lastAttempt' -Quiet`。`False` 或檔案不存在表示這份桌面建置未包含外掛；`True` 表示已編譯，但不能證明目前開啟的 Discord 使用這份建置。請用同一資料夾的 `pnpm inject` 選取實際使用的 Discord（Stable、PTB 或 Canary），再從通知區完全退出並重開。Vesktop 及瀏覽器版不適用。

**`v0.4.5` 手動安裝：** 依照 [Vencord 自訂外掛安裝說明](https://docs.vencord.dev/installing/custom-plugins/)準備原始碼，把 [`integrations/vencord/liuLianAutoShare`](integrations/vencord/liuLianAutoShare) 複製到 `src/userplugins/liuLianAutoShare.discordDesktop`，再於 Vencord 根目錄執行 `pnpm build` 和 `pnpm inject`。

攝影機會以 **Go Live** 分享影像，不會替你開啟語音通話的視訊或在直播中附加麥克風聲音。遇到 Discord 不提供可比對的攝影機識別碼、要求系統來源選擇器，或把選定視窗改成整個應用程式時，外掛會保留手動操作，不會改播其他來源。

兩個程式須以同一 Windows 使用者執行。ToolBox 透過 `%LOCALAPPDATA%\LiuLianToolBox\vencord-share.json` 提供短暫有效的本機請求，不需要開放連接埠或提供 Discord token。Discord 介面更新可能需要同步更新外掛；一般 Discord 用戶可繼續使用原有的手動提示。

## LiuLianBot 功能

| 功能 | 用法 |
| --- | --- |
| 鬧鐘 | 在「Discord 機器人設定」選擇自己的預設電腦。使用 `/toolbox alarm time:2030-06-01T09:00:00+08:00`，或加上 `pc:<名稱或裝置 ID>` 指定另一部自己的電腦。Bot 回覆目標及時間。各機會在本機儲存收到的鬧鐘，ToolBox 開啟期間即使其後斷線仍可響鬧。 |
| 私人語音頻道 | 按「載入我的頻道」，選擇頻道後修改名稱及人數上限。上限為 0 表示不限。儲存時 Bot 會核對當前擁有人、成員及 Bot 的 Discord 權限。 |
| 閒置自動回覆 | 啟用後，滑鼠沒有移動或鍵盤沒有輸入，任何一項達到設定分鐘數，用戶端就會彈出通知。60 秒內可按通知或關閉視窗取消；若閒置條件仍成立且沒有取消，才進入閒置。之後移動滑鼠、使用鍵盤或按通知均會結束閒置。聯絡人使用 `/toolbox contact user:<使用者>` 時，只有所有在線用戶端都已同步確認閒置，Bot 才會自動回覆。 |
| 手動閒置 | 啟用並儲存閒置自動回覆後，在「閒置與自動回覆設定」按「立即進入閒置」。本機即時進入閒置，首次同步便會回報；頭 30 秒內可以繼續使用滑鼠及鍵盤。可設定滿 30 秒後恢復輸入即退出（預設），或保持至手動結束。隨時可按下或關閉閒置通知退出。 |
| 入語音頻道通知 | 已啟用閒置自動回覆的使用者處於閒置時，如有其他成員加入或移入其語音頻道，LiuLianBot 會私訊該成員，送出使用者設定的閒置回覆。Bot 只須在同一伺服器，不用加入語音。同一人於同一使用者的同一段閒置期間離開再加入，不會重收通知。 |
| 五分鐘內私訊留言 | 如對方已啟用並驗證留言箱，入頻通知和 `/toolbox contact` 的閒置回覆都會提示可留言。未滿五分鐘且對方仍然閒置時，每則私訊即時轉送，不用等足五分鐘；後續私訊不會延長時限。若有多位可能收件人，請直接回覆原來的入頻私訊，或用 `/toolbox message` 選人。 |
| 私訊附件 | 圖片及檔案會連同文字轉送，亦可只傳附件。每則最多 10 個檔案；單檔超過 10 MiB 或合計超過 16 MiB 時，整則改用原文、檔名及可能過期的 Discord 下載連結，並提示寄件人。 |
| 訊息類型 | 一般文字、連結、圖片、錄音及檔案均可留言。Discord 原生轉寄、貼圖、投票及互動卡片不會轉送，Bot 會提示寄件人。伺服器及群組聊天不會轉送。 |
| 留言箱 | 先在「留言箱設定」輸入自己在 [LiuLian 郵件服務](https://mail.ttvliulian.com/) 使用的 `@liulian.dev` 地址，要求驗證碼，從該信箱取碼後在選單輸入並儲存。電郵和 Discord 私訊兩種收件方式都要先驗證；ToolBox 不會索取信箱密碼。聯絡人可使用 `/toolbox message` 留言，並用 `/toolbox receipt` 查詢回條。 |
| 外掛程式 | 現階段顯示 TODO/WIP。 |

### 如何授予留言箱及自動回覆權限？

只有 **LiuLianBot 主機管理員**可以授權。請用戶在 Discord「進階」設定開啟開發者模式，然後在自己的帳戶選單選「複製使用者 ID」。在 Bot 主機的 `discord-part/toolbox.json`（或 `LIULIAN_TOOLBOX_CONFIG` 指定的檔案）將該 ID 加入現有的 `users`，保留其他使用者及設定：

```json
{
  "users": {
    "123456789012345678": { "idle": true, "mailbox": true }
  }
}
```

把範例 ID 換成用戶連結 ToolBox 的 Discord 帳戶 ID。首次加入設定檔請重啟 Bot；修改已載入的檔案後，用戶端下次同步便會顯示相應設定頁。授權不等於啟用：管理員須設定 [MailServer 中轉](integrations/liulianbot/README.md#mailserver)，用戶則在選單驗證自己的信箱並啟用留言箱。升級後，舊設定的 `users.<ID>.email` 不會視為已驗證；即使原先選用 Discord 私訊，亦要先驗證信箱。

## 驗證

```sh
dotnet test LiuLianToolBox.slnx -c Release
python3 -m unittest discover -s integrations/mailserver -v
python3 integrations/liulianbot/build.py ../LiuLianBot --test --dotnet dotnet
```

最後一項需要 `LIULIANBOT_TEST_MYSQL` 指向專用 MySQL 測試實例。它會編譯 Bot 擴充，啟動本機服務，以兩個 .NET 用戶端驗證配對、遠端啟動、鬧鐘派送及解除配對。[資料庫設定及整合測試](integrations/liulianbot/README.md#整合測試)
