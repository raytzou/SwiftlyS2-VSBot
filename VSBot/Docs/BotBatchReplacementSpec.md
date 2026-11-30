# 普通 Bot 換批與配額修正規格

- 日期：2026-11-30
- 分支：`fix/bot-batch-replacement`
- 基準：最新 `main` / `origin/main`，`875079b`
- 狀態：首版在本機實測失敗，已依 18:10:08 log 修正配額空窗與命令驗證時機；20:27:23 實測再發現原生計數相等檢查誤擋補入，已移除，待再次回歸。實作紀錄見 BotBatchReplacementFix.md。
- 正式環境證據：`2026-11-30_16-43-40.log`，BotQuota=43、SpawnPointCount=50。

## 目的與已知問題

每次正常回合換批完成後，維持 40 隻普通 Bot、3 隻原有特殊 Bot。特殊 Bot 不因普通 Bot 的換批被踢除。維持既有難度升降、名稱、武器、出生及模型規則。

正式 log 顯示兩隊出生點成功補到 50，首次也成功建立 40 隻普通 Bot。16:44:48 踢掉 40 隻後，只成功建立編號 44～63 的 20 隻；maxplayers 為 64。後續出現 Team is full、新 Bot 立即被踢、最後特殊 Bot 也被踢的連鎖異常。

目前程式在 OnRoundEnd 先 KickNormalBot，再呼叫 FillNormalBot。前者送出多筆 kick 並立刻設定 bot_quota 3；後者只等一次世界更新便一次新增 40 隻，沒有確認上一批已完成離線清理。

最強的假設是舊 Bot 清理、新 Bot 建立及引擎配額管理互相重疊。原本 23 隻 Bot 加 20 隻替換者及一名玩家是 44；43 隻加 40 隻替換者及一名玩家可能達 84，超過 64。這支持換批容量問題，但尚未由執行時資料完整證實後續 Team is full 與踢除的每個原生呼叫來源。

本機最新版 server.dll 的 Fix_BotAdd_Quota_Logic signature 唯一匹配 RVA 0x2BAD5E，+3 仍是 `44 0F 4E C2` / `cmovle r8d, edx`，與原 patch 目的相符。正式環境與本機的不同安裝路徑不是問題成因；本次不以路徑差異推翻 log 或逆向結果，也不把沒有舊版本對照的分析寫成已證明 Valve 更新造成問題。

## 修正原則

1. 以本批舊 SessionId 的離線通知與執行時檢查控制補入，不用固定秒數、OnTick 輪詢或無限 Retry。
2. 一次只有一個普通 Bot 換批工作；建立前先完成移除，不能兩個入口各自 FillNormalBot。
3. 不在舊 Bot 還沒離開時將配額直接壓到 3；每隻本批 Bot 原生離線完成後，以 ConVar API 同步設定 quota = 保留特殊 Bot 數 + 待離線舊 Bot 數，防止引擎補回已空出的名額。
4. 不改 PatchService、AddMoreSpawnPoints、特殊 Bot 模型、random spawn、武器 timer 或玩家 UI。
5. 使用現有地圖生命週期保護；換批跨越 RoundEnd 到 RoundStart，不放入會在 OnRoundStart 被取消的 `_roundWork`。

## 預計修改的位置與方法

### BotModule.ReplaceNormalBots()

取代 OnRoundEnd 的 KickNormalBot + FillNormalBot 組合。

- 複製符合既有 NormalBotNameRegex 的有效普通 Bot 清單，捕捉 SessionId；不保留延後使用的 IPlayer。
- 先建立完整待離線集合，再發送 kick，避免同步離線事件抵達時集合尚未建好。
- 同一筆工作記住目標數量、難度、名稱等建立參數，避免 callback 使用一半新、一半舊的設定。
- 踢除僅針對捕捉的普通 Bot；執行命令前再次核對 session，命令名稱正確引用。不改成 bot_kick 全部，也不假設原生 bot_kick 與 kick 對配額的副作用相同。
- 不再在此處直接執行 bot_quota 3。
- 若沒有舊普通 Bot，直接排程一次完成檢查；有舊 Bot 則等待本批的離線通知。
- 工作存在時不再重複送 kick 或排第二批 fill；重複要求只記錄一次可診斷的警告。

### BotModule.OnBotDisconnect(ulong sessionId)

改由 Main.Events.OnBotClientDisconnected 接收 Core.Event.OnClientDisconnected，使用通知結束前仍存在的玩家物件取得 SessionId，再交給此方法比對待離線集合。人類或非本批 session 不會推進工作。既有 PlayerDisconnectHandler／ClearBotResources 不修改。

- 只移除待離線集合內的 SessionId。非本批的 Bot、特殊 Bot、重複通知不會推進工作。
- 每次有效通知後，立即透過 `_core.ConVar.Find<int>("bot_quota")!.Value` 更新配額；不可使用會排入命令緩衝的 ExecuteCommand。最後一個通知再排程 TryCompleteNormalBotReplacement。
- 核對 SwiftlyS2 v1.5.1 後確認 Core 通知在原生 ClientDisconnect 返回後發送，而 Swiftly session 在通知返回後才移除。因此 callback 仍需離開通知堆疊，於下一次世界更新檢查 session 與原生隊伍容量；不在通知內直接新增 Bot。
- ClearBotResources 保持資源清理語意，不能把換批通知藏在其中，因為 RespawnBot 也會呼叫它。

### BotModule.TryCompleteNormalBotReplacement()

- 透過現有 NextMapWorldUpdate 排程，並確認工作仍是原來那一筆；清理後新工作的 callback 不得被舊 callback 誤執行。
- 檢查舊 session 已不存在或失效，且有效普通 Bot 清單已沒有上一批；確認三隻特殊 Bot 各一隻且 session 未被替換。原生隊伍計數不要求與 managed 玩家數相等；只用於計算剩餘容量。
- 已核對 SwiftlyS2 1.5.1 的 session 移除與原生離線次序，詳見修正文件。不能單靠「集合已清空」便認定 slot 已釋放，也不以 IsAlive 判斷離線完成。
- 檢查仍不符合時，不硬塞新 Bot、不自動增加 callback 層數。記錄實際狀態並結束本筆工作，視為修正驗證失敗，而非宣稱成功；下一次正常換批要求可重新開始。
- 通過後，透過 ConVar API 同步確認 bot_quota 為實際保留 Bot 數（正常應為 3），隨即排入本批具名新增命令。原生 patch 保留成功 bot_add 後 quota +1 的行為。
- 建立前確認容量條件可容納目標 Bot 與當前人類玩家。client 計數改為有效 Controller 且 Connected 非 Disconnected／NeverConnected；包含連線中、重連、保留、離線處理中與觀戰者，不要求 Pawn。不得以 PlayerCount 或原始 GetAllPlayers 長度取最大值代替占用名額。無法容納時明確報告，不無限補入。
- ExecuteCommand 是 ServerCommand 命令緩衝，送出不等於執行。保留工作到下一次世界更新，由 VerifyNormalBotReplacement 檢查指定名稱各一隻且隊伍正確、特殊 session 保留、總數與 quota 正確，再結束工作。這一次排程只用於驗證，不是重試。不得盲目把最終 quota 拉到 43。

### FillNormalBot 與 Warmup

把「實際執行具名新增」與「等待換批條件」分開，避免 TryComplete 再呼叫一個內含不必要排程的 FillNormalBot。Warmup 首次補入沿用既有必要排程，但共用實際新增方法，保持數量計算為 BotQuota 減特殊 Bot 數量。

### ClearMapResources 與卸載

清除待離線集合、工作參數與排程標記；利用既有 map generation 使舊 callback 失效。確認插件 Unload 的現有 CancelMapInitialization 呼叫鏈確實到達 Bot 清理，必要時補上，不能遺留等待工作。RoundStart 不清除本批工作。

## 配額與原生事件次序：實作驗證門檻

18:10:08 本機 log 已證實首版保留 quota=43 等待所有離線的設計有錯：引擎先補入不同難度、分散兩隊的 Bot，再使指定換批中止。現改為每隻原生離線後同步縮減 quota，不等待下一世界更新才縮減。

實作時先核對／記錄以下順序：最後一個 disconnect、原生 slot／隊伍計數清理、下一次世界更新、配額管理、新批建立。目標是在清理完成後、引擎自行補入之前完成具名替換。

若引擎在此之前已補入非預期 Bot，或者 managed session 已移除但原生剩餘容量仍不足以容納目標批次，本版設計不可直接視為完成。需依查到的原生／Framework 完成事件調整入口，更新本規格；不偷偷改成 Timer、OnTick、禁用原生配額管理或擴大 binary patch。也不直接刪掉非本插件管理的 Bot。

## 最少除錯資訊

僅在換批開始、最後離線後的完成檢查、建立結束三個位置，依 `if (config.CurrentValue.IsDebug)` 輸出 LogInformation：

- map、目標普通 Bot 數、舊 session 剩餘數、有效普通／特殊／總玩家數。
- bot_quota 在三個階段的值，以及已確認能安全取得的原生隊伍人數／容量。
- 成功建立的具名普通 Bot 數；不能把送出 40 次命令記為成功建立 40 隻。

異常中止以一筆 Warning 記錄原因與實際數量。沒有每 tick 或每隻 Bot 的常態洗版輸出，不提交原始 log、dump 或二進位分析工具。

## 驗收與測試

1. BotQuota=43、SpawnPointCount=50，Warmup 結束後確認 40 普通 + 3 特殊。
2. 正常遊玩跨多回合，包含同難度與升降難度；每次換批後皆為 43，名稱與難度正確，特殊 Bot session 維持。
3. 快速 !slay 結束回合，確認無重複 fill、無 Team is full、無非預期 Bot、無特殊 Bot 被踢。
4. 回合邊界換地圖、同名圖重載與卸載，確認舊工作不會在新地圖補 Bot。
5. 多位人類玩家與 BotQuota=23 回歸；容量真的不足時清楚記錄，不以補丁掩蓋上限。
6. 模擬延後／重複離線通知與 slot 被新 session 使用，驗證不提早補入、不因舊通知完成新工作、不踢掉新 session。
7. 編譯、diff 檢查與小範圍流程測試；正式 server 測試是必要驗收，替身測試不能證明原生清理順序。

## 預計 Commit

- 規格文件已獨立提交：`0f0abc0`。
- `fix(bots): wait for normal bot removal before replacement`：換批協調、離線通知、清理與配額順序作為同一完整修正。
- 完成驗證後更新修正文件，記錄實際方法、commit 與人工測試結果；是否另拆 docs commit 視工作階段而定。

實作已依後續授權完成並提交；尚未 push。
