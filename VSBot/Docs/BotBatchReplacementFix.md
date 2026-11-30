# 普通 Bot 換批修正紀錄

- 日期：2026-11-30
- 分支：`fix/bot-batch-replacement`
- 基準：`main` / `875079b`
- 相關規格：`BotBatchReplacementSpec.md`
- 狀態：程式與本機驗證完成，CS2 server 行為待使用者實測。

## 問題與修正

正式環境 BotQuota=43、SpawnPointCount=50，首批 40 普通 + 3 特殊 Bot 正常，但換批只有部分普通 Bot 加入，後續又出現 Team is full 及特殊 Bot 被踢。原本在發送 kick 後立即把 quota 降成 3，再假設下一次世界更新可以補入 40 隻，缺乏清理完成條件。

改由 BotModule.ReplaceNormalBots 建立單一換批工作，先捕捉全部舊普通 Bot SessionId、三隻特殊 Bot SessionId 與目標名稱／難度／隊伍，再踢普通 Bot。移除階段保持 quota，不先壓成 3。

透過 SwiftlyS2 Core 的 OnClientDisconnected 確認原生離線呼叫已返回。最後一個本批 Session 通知到達後，只排程一次世界更新；TryCompleteNormalBotReplacement 檢查：

1. 全部舊 session 已從 PlayerManager 移除。
2. 剩下的 Bot 恰好為原來三隻特殊 Bot，session 與名稱皆符合；無非預期自動補入的 Bot。
3. 原生隊伍人數與有效玩家的隊伍人數一致。
4. client 與原生隊伍容量足以容納目標數量。此流程沿用既有 Warmup／RoundEnd 的 mp_randomspawn=0，容量採 SpawnPointCount 與 MaxNum 的較小值。

符合後才重設 quota 為保留 Bot 數，接著同步送出具名 bot_add。不再額外呼叫一個內含排程的 FillNormalBot。Warmup 共用此流程，沒有舊普通 Bot 時直接排程檢查。

工作以物件身分區分，防止舊 callback 完成新工作；重複離線通知只會移除同一 session 一次。ClearMapResources 清除工作，既有 map generation 阻止跨圖 callback。Main.Unload 已透過 CancelMapInitialization 呼叫 ClearMapResources，無需新增卸載機制。RoundStart 不取消換批工作。

## 與原規格的具體調整

原規格預計接在 Pre PlayerDisconnectHandler；查閱 Framework 實作後，改成註冊／解除註冊 Core.Event.OnClientDisconnected，既有 Pre handler 保持原樣。

核對版本為 NuGet 1.5.1 對應的 commit `821ccf1acd11e81423238ee17e8873e08ebe68f0`：

- [原生 ClientDisconnectHook](https://github.com/swiftly-solution/swiftlys2/blob/821ccf1acd11e81423238ee17e8873e08ebe68f0/src/server/players/manager.cpp)：先呼叫原函式，再發通知，最後 UnregisterPlayer。
- [PlayerManagerService](https://github.com/swiftly-solution/swiftlys2/blob/821ccf1acd11e81423238ee17e8873e08ebe68f0/managed/src/SwiftlyS2.Core/Modules/Players/PlayerManagerService.cs)：移除玩家時刪除 session 對應，GetPlayerFromSessionId 本身只是字典查詢。
- [世界更新 Hook](https://github.com/swiftly-solution/swiftlys2/blob/821ccf1acd11e81423238ee17e8873e08ebe68f0/src/engine/gameevents/gameevents.cpp)：原生 PreWorldUpdate 返回後才通知 managed callback。

這比 Pre game event 更精確，但不是原生 quota manager 完整排序的證明。若某版 runtime 的清理／自動補入行為仍使條件不符，本版會警告並停止該次換批，不以多層排程或固定秒數掩蓋。沒有 OnTick、Timer、Retry 或新的 Map Generation。

## 記錄與失敗行為

IsDebug=true 時，在 remove／check／added 三個階段輸出 LogInformation：目標數、待離線數、Bot／client 數、quota、兩隊原生人數／出生點數／上限。沒有每 tick 輸出。

- `Bot replacement aborted`：檢查不符，該次不新增 Bot；輸出原因與數量。需要保留完整 log 進一步調查，不算驗收成功。
- `Bot replacement incomplete`：具名命令送出後觀察到的數量不足；不把命令次數當成功數，不自動重試。
- `Bot replacement failed`：新增命令拋例外；記錄例外並釋放工作，避免永久擋住下次正常換批要求。
- 若原生離線通知一直未到達，工作維持等待；重複要求不再踢一次。換圖／卸載會清理，不加入 timeout timer。

不改 PatchService、AddMoreSpawnPoints、ModelService、Mimic 延後套用、出生與武器 timer。raw log、dump、反組譯工具及測試替身留在 Repository 外。

## Commit

| Commit | 內容 |
| --- | --- |
| `0f0abc0` | 提交換批規格、正式環境證據與驗證門檻。 |
| `8311e72` | 以原生離線通知協調換批，調整 quota 時機、驗證 session／容量、整合 Warmup 並加上有條件的診斷。 |
| 本文件的 docs commit | 更新規格與實際實作差異、Framework 依據及測試步驟。 |

## 本機驗證

- `dotnet build VSBot.slnx --no-restore -v quiet`：0 errors、14 個既有 Buy 選單棄用警告。
- diff 檢查以 cr-at-eol 接受既有 CRLF 格式，通過。
- Repository 外的測試連結實際 BotModule.Replacement.cs、BotProfile.cs，用簡化 Framework／原生計數替身執行 17 項斷言並正常退出。涵蓋正常 40 隻換批、Warmup、同步及延後通知、重複要求、無關通知、session 尚未移除、隊伍計數未恢復、自動補入、特殊 session 被替換、容量不足、舊圖 callback 與命令例外後恢復。
- 測試沒有啟動 CS2，不模擬引擎真正清理與 quota manager 時序，不能當作正式環境通過。

## Server 測試步驟

1. 使用本分支建置，維持 BotQuota=43、SpawnPointCount=50。第一輪可保持原本 IsDebug 值；確認 Warmup 結束後是 40 普通 + 3 特殊 Bot。
2. 正常玩至少五回合，包含維持難度、升級與降級。每回合確認總數 43、三隻特殊 Bot 持續存在、普通 Bot 名稱與難度正確；查看 `bot_quota` 應為 43。
3. 重複快速 `!slay @ct`（Bot 在 T 時改用 @t），確認沒有 Team is full、非預期 Bot 或連鎖踢除，random spawn 及武器行為仍正常。
4. RoundEnd／Freeze Time 換圖及同名地圖重載，確認舊批次沒有在新圖建立。多位人類玩家及 BotQuota=23 再回歸。
5. 若數量不符，保留完整 log；必要時以 IsDebug=true 重測，提供 remove/check/added 或 aborted/incomplete 的上下文。注意專案既有 IsDebug=true 也會改變 Bot 移動／cheats 行為，不適合直接當正常遊玩驗收。

通過條件是每次都恢復 40+3 且無異常踢除，不是只要 server 沒有 crash。這次未變更正式 server 檔案、cfg 或部署插件。
