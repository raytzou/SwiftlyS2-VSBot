# BotModule.Replacement 流程說明

對應分支：`fix/bot-batch-replacement`  
程式位置：`VSBot/Modules/BotModule.Replacement.cs`

此檔負責「保留特殊 Bot、移除舊普通 Bot、補入指定名稱與難度的普通 Bot」。同一時間只允許一個換批工作，資料保存在 `BotReplacement`。

## 整體順序

```text
Warmup 結束 → FillNormalBot ──────────────┐
RoundEnd（CurrentRound > 0）─────────────┤
                                       ↓
                              ReplaceNormalBots
                              建立快照、送出 kick
                                       ↓
                              OnBotDisconnect
                              逐隻確認離線、同步降低 quota
                                       ↓ 待離線數歸零
                              QueueReplacement
                                       ↓ 下一次世界更新
                              TryCompleteNormalBotReplacement
                              檢查身分與容量、送出具名 bot_add
                                       ↓ 下一次世界更新
                              VerifyNormalBotReplacement
                              核對結果、結束工作
```

沒有舊普通 Bot 時，直接從 `ReplaceNormalBots` 進入 `QueueReplacement`。

## 每個 method 做什麼

### ReplaceNormalBots()

1. 地圖未啟用就返回；已有換批工作、特殊 Bot 未到齊或設定數量不合法時，記錄警告並返回。
2. 以 `NormalBotNameRegex` 找出舊普通 Bot，保存舊 session、待離線 session、特殊 Bot 身分，以及本批的名稱、難度、敵方隊伍。
3. 普通 Bot 目標數為 `BotQuota - BotProfile.Special.Count`。例如 43 隻總額，補入 40 隻普通 Bot。
4. 逐隻送出具名 `kick`。若重新查詢時已不是有效 Bot，從待離線集合移除；完整舊 session 快照仍保留供後續檢查。
5. 沒有需要等待的 session 時，排程補入檢查；否則等待離線事件。

此時不先將 quota 壓到特殊 Bot 數，以免引擎自行挑選 Bot 踢除。

### OnBotDisconnect(sessionId)

由 `Main.OnBotClientDisconnected` 轉交 Core 的離線通知；此時原生離線處理已返回，但 Swiftly 尚未完成 session 解除登錄。

- 只處理目前工作正在等待的 session，其他玩家及重複通知直接忽略。
- 移除該 session，立即用 ConVar API 設定 `bot_quota = 特殊 Bot 數 + 待離線舊 Bot 數`。
- 最後一隻確認離線後，呼叫 `QueueReplacement`。

quota 必須同步設定，不能改成排隊的 console 命令，否則引擎可能趁空檔自動補出非指定 Bot。

### QueueReplacement(batch)

以 `CompletionQueued` 保證同一批只排程一次，再透過 `NextMapWorldUpdate` 執行補入檢查。這讓離線通知與 session 解除登錄先結束。

此旗標代表「已排程」，不是「換批成功」。

### TryCompleteNormalBotReplacement(batch)

先以物件身分確認 callback 仍屬於目前工作，再檢查：

- 舊普通 Bot session 已全部解除登錄。
- 現有有效 Bot 恰好只有原來的特殊 Bot，session 與名稱一致。
- GameRules 可用。
- client 空位與敵方隊伍容量足以容納本批普通 Bot；隊伍容量取出生點數與隊伍上限的較小值。

條件不符就輸出 `aborted`，清除工作，不新增 Bot。原生隊伍人數只用於容量計算，不要求與 managed 玩家數相等。

條件通過後，同步將 quota 設為現有 Bot 數，逐一送出指定隊伍、難度與名稱的 `bot_add`，再排程下一次世界更新驗證。命令有緩衝，因此不能送出後立即計數，也不能提前清除工作。新增區段拋出例外時，記錄 `failed` 並清除工作。

### VerifyNormalBotReplacement(batch)

確認仍是目前工作後，清除 `_replacement`，核對：

- 每個指定名稱在目標隊伍恰好一隻。
- 原來的特殊 Bot session 與名稱仍存在。
- Bot 總數等於普通 Bot 目標數加特殊 Bot 數，且 quota 等於 Bot 總數。

不符就輸出 `incomplete`，不自動補入或重試。這裡驗證名稱與隊伍，沒有另外讀取每隻 Bot 的實際 AI 難度；難度由前一步的新增命令指定。

### CountOccupiedClients()

計算 Controller 有效，且連線狀態不是 `Disconnected`／`NeverConnected` 的玩家數，供 client 容量檢查使用。

連線中或尚未 Spawn 的玩家也占名額，因此不能用要求 Pawn 的 `IPlayer.IsValid` 篩選；也不直接使用可能包含非活躍資料的 `PlayerCount` 或登錄總數。

### LogReplacement(stage, batch)

僅在 `IsDebug=true` 時使用 `LogInformation`，於 `remove`、`check`、`added` 記錄目標數、待離線數、Bot／client 數、quota 與隊伍容量。

這是階段資訊，`added` 本身不代表驗證成功。失敗警告不受此 debug 開關限制。

## 工作如何結束

- 正常驗證、補入前檢查失敗或新增區段發生例外，都會清除目前工作。
- `ClearMapResources` 清除工作並更新地圖世代；`NextMapWorldUpdate` 阻止舊圖 callback 執行。
- 一般回合資源清理不清除此工作，避免跨 RoundEnd／RoundStart 的換批被中斷。
- 若等待的離線通知未到，工作會繼續等待；沒有 timeout、輪詢或自動重試。

## 未來接入 Boss 時要注意

目前流程只認得「普通 Bot」與「既有特殊 Bot」，尚未支援 Boss。接入前需明確決定 Boss 是否占 BotQuota、是否取代普通／特殊 Bot，以及何時生成與離場。

| 目前假設 | Boss 接入時的影響 |
| --- | --- |
| 普通 Bot 依名稱規則辨識 | Boss 名稱若符合規則，可能被當成舊普通 Bot 踢除。 |
| 補入前只允許原來的特殊 Bot 存在 | 額外生成 Boss 或替換特殊 Bot session，會使檢查中止。 |
| 目標數固定為 quota 減特殊 Bot 數 | 不會自動為 Boss 預留名額。 |
| 離線時 quota 只計算特殊 Bot 與待離線普通 Bot | 額外 Boss 不在計算內，可能造成引擎人口控制與預期衝突。 |
| 名稱、難度、隊伍在建立工作時固定 | 工作途中改設定不會改變本批目標。 |
| 驗證要求固定總數與特殊 Bot 身分 | 補入與驗證之間新增／踢除 Boss 或其他 Bot，可能使驗證失敗。 |

Boss 流程應與換批統一協調保留名單、目標數量與 quota；不要另開一條獨立的新增／踢除流程，讓兩邊同時管理同一批 Bot。僅修改 `BotQuota` 或把 Boss 加入特殊 Bot 清單，不能視為已完成整合。

屬性用途與歷次修正詳見 [BotBatchReplacementFix.md](BotBatchReplacementFix.md)；原始規格見 [BotBatchReplacementSpec.md](BotBatchReplacementSpec.md)。
