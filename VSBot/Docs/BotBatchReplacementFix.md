# 普通 Bot 換批修正紀錄

- 日期：2026-11-30
- 分支：`fix/bot-batch-replacement`
- 基準：`main` / `875079b`
- 相關規格：`BotBatchReplacementSpec.md`
- 狀態：首版 8311e72 已在使用者本機實測失敗；00a8726 修正本次退化，等待新一輪 CS2 實測。

## 問題與修正

正式環境 BotQuota=43、SpawnPointCount=50，首批 40 普通 + 3 特殊 Bot 正常，但換批只有部分普通 Bot 加入，後續又出現 Team is full 及特殊 Bot 被踢。原本在發送 kick 後立即把 quota 降成 3，再假設下一次世界更新可以補入 40 隻，缺乏清理完成條件。

改由 BotModule.ReplaceNormalBots 建立單一換批工作，先捕捉全部舊普通 Bot SessionId、三隻特殊 Bot SessionId 與目標名稱／難度／隊伍，再踢普通 Bot。發送 kick 前不先壓成 3；每隻本批 Bot 確認原生離線後，立即使用 ConVar API 設定 quota = 特殊 Bot 數 + 尚未離線舊 Bot 數（43 → 42 → … → 3），不留下引擎自動補入的目標名額。

透過 SwiftlyS2 Core 的 OnClientDisconnected 確認原生離線呼叫已返回。最後一個本批 Session 通知到達後，只排程一次世界更新；TryCompleteNormalBotReplacement 檢查：

1. 全部舊 session 已從 PlayerManager 移除。
2. 剩下的 Bot 恰好為原來三隻特殊 Bot，session 與名稱皆符合；無非預期自動補入的 Bot。
3. 原生隊伍人數與有效玩家的隊伍人數一致。
4. client 與原生隊伍容量足以容納目標數量。此流程沿用既有 Warmup／RoundEnd 的 mp_randomspawn=0，容量採 SpawnPointCount 與 MaxNum 的較小值。

符合後透過 ConVar API 同步確認 quota 為保留 Bot 數，接著送出具名 bot_add。ExecuteCommand 對應 ServerCommand 命令緩衝；工作保留到下一次世界更新，再核對每個指定名稱各一隻且在目標隊伍、特殊 session、總數與 quota，不能把剛送出命令後的即時數量當作結果。不再額外呼叫一個內含排程的 FillNormalBot。Warmup 共用此流程，沒有舊普通 Bot 時直接排程檢查。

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
- `Bot replacement incomplete`：下一次世界更新檢查到名稱、隊伍、特殊 session、總數或 quota 不符；不把命令次數當成功數，不自動重試。
- `Bot replacement failed`：新增命令拋例外；記錄例外並釋放工作，避免永久擋住下次正常換批要求。
- 若原生離線通知一直未到達，工作維持等待；重複要求不再踢一次。換圖／卸載會清理，不加入 timeout timer。

不改 PatchService、AddMoreSpawnPoints、ModelService、Mimic 延後套用、出生與武器 timer。raw log、dump、反組譯工具及測試替身留在 Repository 外。

## Commit

| Commit | 內容 |
| --- | --- |
| `0f0abc0` | 提交換批規格、正式環境證據與驗證門檻。 |
| `8311e72` | 以原生離線通知協調換批，調整 quota 時機、驗證 session／容量、整合 Warmup 並加上有條件的診斷。 |
| `fb7563c` | 首版文件與測試紀錄；其 17 項替身測試未涵蓋引擎自動補入空窗及命令緩衝，未能抓到本次退化。 |
| `00a8726` | 原生離線通知內同步縮減 quota，補入後延後驗證名稱／隊伍／特殊 session／總數／quota，保留工作直到驗證。 |
| 本次 docs commit | 更新本機失敗證據、61 項斷言結果與回歸步驟。 |

## 18:10:08 本機實測失敗與修正依據

使用者提供的是本機 log `2026-11-30_18-10-08.log`。18:10:46 首批曾被誤報 expected 40 / observed 0，後續實際存在 Regular#01～#40，證明命令剛排入就計數不正確。18:11:19 舊普通 Bot 被踢後，引擎自行補入 GemaHaijin／Dorei 等非指定難度名稱，並加入 T／CT 兩隊；接著出現 aborted、bots=43、nativeTeam=22、quota=43。這是首版未縮減 quota 的實作錯誤，不是本次有證據顯示 Fix_BotAdd_Quota_Logic 失效。

`EngineService.ExecuteCommand` 呼叫 NativeEngineHelpers，最後進入 `g_pGameEngine->ServerCommand(command)`；`ConVar<int>.Value` 則透過 NativeConvars.SetValuePtr 設定，不經 console 命令緩衝。因此離線通知內使用後者，避免再排一條 bot_quota 命令造成時間差。未改 bot_quota_mode、bot_join_team 或原生 patch。

## 本機驗證

- 編譯輸出 0 errors、14 個既有 Buy 選單棄用警告。dotnet CLI 在印出完成後未退出，已中止等待；不把該 CLI session 稱為正常退出。
- diff 檢查以 cr-at-eol 接受既有 CRLF 格式，通過。
- Repository 外測試連結實際 BotModule.Replacement.cs 與 BotProfile.cs。替身改為命令緩衝，下一次模擬世界更新先處理命令，並逐隻檢查離線後 quota 不高於或低於剩餘人口。
- 61 項斷言通過（其中 40 項為逐隻離線檢查）；另涵蓋 Warmup、五次換批、重複／無關通知、驗證前拒絕重入、Session／原生計數／容量不足、換圖取消與錯誤隊伍偵測。
- dotnet run 在輸出完成後同樣未退出，已中止；隨後直接執行 Verify.exe，61 項斷言再次通過並以 exit code 0 正常結束。
- 替身不是真實 CS2 quota manager。本次沒有啟動、修改或部署本機／正式 server，仍需下方實測。

## Server 測試步驟

1. 使用本分支建置，維持 BotQuota=43、SpawnPointCount=50。第一輪可保持原本 IsDebug 值；確認 Warmup 結束後是 40 普通 + 3 特殊 Bot。
2. 正常玩至少五回合，包含維持難度、升級與降級。每回合確認總數 43、三隻特殊 Bot 持續存在、普通 Bot 名稱與難度正確；查看 `bot_quota` 應為 43。
3. 重複快速 `!slay @ct`（Bot 在 T 時改用 @t），確認沒有 Team is full、非預期 Bot 或連鎖踢除，random spawn 及武器行為仍正常。
4. RoundEnd／Freeze Time 換圖及同名地圖重載，確認舊批次沒有在新圖建立。多位人類玩家及 BotQuota=23 再回歸。
5. 若數量不符，保留完整 log；必要時以 IsDebug=true 重測，提供 remove/check/added 或 aborted/incomplete 的上下文。注意專案既有 IsDebug=true 也會改變 Bot 移動／cheats 行為，不適合直接當正常遊玩驗收。

通過條件是每次都恢復 40+3 且無異常踢除，不是只要 server 沒有 crash。這次未變更正式 server 檔案、cfg 或部署插件。

本次回歸請重新載入修正版後開新地圖，避免沿用上一版已污染的 Bot 隊伍與配額。至少確認第二、第三回合：40 隻普通 Bot 全部是當前難度的指定名稱、只在任務敵方隊伍、三隻特殊 Bot 保留，bot_quota=43。不能只以總數為 43 判定成功。
