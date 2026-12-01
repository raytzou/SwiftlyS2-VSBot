# 普通 Bot 換批修正紀錄

- 日期：2026-11-30
- 分支：`fix/bot-batch-replacement`
- 基準：`main` / `875079b`
- 相關規格：`BotBatchReplacementSpec.md`
- 狀態：2026-12-01 使用者確認多回合、換圖及回合開始快速 `!slay` 測試符合預期，沒有再出現 Bot 數量或難度異常；目前進入 Code Review。下方保留各版失敗與修正紀錄。

## 問題與修正

正式環境 BotQuota=43、SpawnPointCount=50，首批 40 普通 + 3 特殊 Bot 正常，但換批只有部分普通 Bot 加入，後續又出現 Team is full 及特殊 Bot 被踢。原本在發送 kick 後立即把 quota 降成 3，再假設下一次世界更新可以補入 40 隻，缺乏清理完成條件。

改由 BotModule.ReplaceNormalBots 建立單一換批工作，先捕捉全部舊普通 Bot SessionId、三隻特殊 Bot SessionId 與目標名稱／難度／隊伍，再踢普通 Bot。發送 kick 前不先壓成 3；每隻本批 Bot 確認原生離線後，立即使用 ConVar API 設定 quota = 特殊 Bot 數 + 尚未離線舊 Bot 數（43 → 42 → … → 3），不留下引擎自動補入的目標名額。

透過 SwiftlyS2 Core 的 OnClientDisconnected 確認原生離線呼叫已返回。最後一個本批 Session 通知到達後，只排程一次世界更新；TryCompleteNormalBotReplacement 檢查：

1. 全部舊 session 已從 PlayerManager 移除。
2. 剩下的 Bot 恰好為原來三隻特殊 Bot，session 與名稱皆符合；無非預期自動補入的 Bot。
3. GameRules 可用。原生隊伍人數僅用於容量計算，不要求與 managed 玩家清單計數相等。
4. client 與原生隊伍容量足以容納目標數量。此流程沿用既有 Warmup／RoundEnd 的 mp_randomspawn=0，容量採 SpawnPointCount 與 MaxNum 的較小值。

符合後透過 ConVar API 同步確認 quota 為保留 Bot 數，接著送出具名 bot_add。ExecuteCommand 對應 ServerCommand 命令緩衝；工作保留到下一次世界更新，再核對每個指定名稱各一隻且在目標隊伍、特殊 session、總數與 quota，不能把剛送出命令後的即時數量當作結果。不再額外呼叫一個內含排程的 FillNormalBot。Warmup 共用此流程，沒有舊普通 Bot 時直接排程檢查。

工作以物件身分區分，防止舊 callback 完成新工作；重複離線通知只會移除同一 session 一次。ClearMapResources 清除工作，既有 map generation 阻止跨圖 callback。Main.Unload 已透過 CancelMapInitialization 呼叫 ClearMapResources，無需新增卸載機制。RoundStart 不取消換批工作。

## BotReplacement 的用途與欄位

`BotReplacement` 是 BotModule 內單次普通 Bot 換批的工作資料，不是單隻 Bot 的模型，也不是獨立服務。它把同一次工作的目標與進度放在一起，避免延後 callback 使用到另一批的資料。

| 屬性 | 作用與意圖 |
| --- | --- |
| `OldSessions` | 開始換批時的舊普通 Bot SessionId 完整快照。離線時不移除此集合的內容，補入前仍須確認所有舊 session 都已解除登錄。 |
| `PendingSessions` | 與 OldSessions 分開建立的待離線集合；收到本批離線通知後移除對應 session，用剩餘數量調整 quota，歸零後排程補入。重複或無關通知不會再次扣除。 |
| `SpecialSessions` | 應保留的特殊 Bot SessionId 與名稱快照。數量用於 quota 計算，身分與名稱用於補入前後檢查，避免只確認「還有三隻」卻漏掉特殊 Bot 已被替換。 |
| `Names` | 建立工作時依當時等級與目標數量產生的普通 Bot 名稱陣列；長度用於容量判斷，名稱用於具名新增及結果核對。 |
| `Difficulty` | 本批建立時決定的難度，延後執行 bot_add 時沿用，不重新讀取可能已變動的等級。 |
| `Team` | 本批建立時決定的敵方隊伍，讓容量判斷、bot_add 與結果驗證使用相同目標。 |
| `CompletionQueued` | 同一批是否已排程補入檢查。最後一筆離線通知與踢除迴圈結尾都可能要求排程，以此避免重複執行；不代表補入已成功。 |

`ReplaceNormalBots` 建立工作並交給 `_replacement` 保存；離線事件更新待離線集合，補入及驗證 callback 則透過 `ReferenceEquals(_replacement, batch)` 確認仍是同一工作。驗證結束、檢查失敗或換圖清理會釋放目前工作；RoundStart 不取消尚在進行的換批。

使用 class 是因為離線事件與 callback 必須共用同一份可更新進度及物件身分；`sealed` 表示沒有繼承擴充的需求。`required` 要求建立時提供資料，`init` 限制屬性重新指派，但不會讓 HashSet、Dictionary 或陣列內容不可變。除 PendingSessions 與 CompletionQueued 外，其餘內容在此流程中視為快照，不再修改。

`BotReplacement` 現在位於 `BotModule.Replacement.cs` 的 `BotModule` 宣告下方，與其同屬 `VSBot.Modules` namespace，型別為非巢狀的 `internal sealed class`。這讓主要流程先呈現，輔助資料的定義集中於檔案末尾；可見範圍為同一 assembly。類別與全部屬性的 XML summary 已改為英文，本文件維持中文。此次重構未變更換批流程、屬性、物件身分檢查或排程行為，亦未新增介面或服務。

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
| `7704d8f` | 更新 18:10 本機失敗證據與 61 項斷言結果。 |
| `a531777` | 移除原生／managed 計數必須相等的誤擋條件；保留原生容量與 Session 驗證。 |
| `76e82c3` | 記錄 20:27 本機 log、原因與 62 項斷言結果。 |
| `23d39ab` | 換圖後 client 容量計數改用 Controller 連線狀態，並補足 aborted 的實際計數資訊。 |
| `0176876` | 記錄第二張地圖的失敗與 64 項斷言結果。 |
| `2a9f048` | 補上 BotReplacement 屬性說明、工作資料設計說明及使用者回歸測試結果。 |
| 本次 `refactor(bot)` commit | 將 BotReplacement 移至同檔案 BotModule 下方，改為同 namespace 的 internal sealed class，並將 XML summary 改為英文；不變更執行邏輯。 |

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

## 20:27:23 本機實測：第二回合只有特殊 Bot

20:28:42 log 明確記錄：`Bot replacement aborted: native team count has not converged with connected players; pending=0, bots=3, nativeTeam=4, quota=3.` 40 隻舊普通 Bot 已踢除，quota 已降為 3，沒有重現上一版補出非指定 Bot 的情況。這次是插件自己的相等檢查阻止具名補入，不是 log 顯示 bot_add 執行失敗。

原生計數 4 與 managed 有效隊伍玩家數不相等的內部原因，這份 log 無法單獨確定；不再把相等視為清理完成的必要條件。舊 session 必須全部移除、三隻特殊 Bot session 必須保持、沒有非預期 Bot，以及 client／原生隊伍剩餘容量檢查都保留。容量仍使用原生計數計算，因此不是忽略引擎的人數上限。

新增以 nativeTeam=4、managed=3 重現的測試：容量足夠時應建立 40 隻指定 Bot；另測 nativeTeam=11、容量=50 時不可再補 40。累計 62 項斷言通過，Verify.exe exit code 0；本次編譯正常退出，0 errors、14 個既有警告。沒有新增等待、輪詢或重試。

請重新載入本分支並開新地圖，維持 43／50；先測第一回合結束到第二回合，確認恢復 40 普通 + 3 特殊且普通 Bot 都在敵方、難度名稱正確，再連續測第三至第五回合與快速 !slay。此次實際 CS2 結果仍待使用者確認。

## 20:32:51 本機實測：第二張地圖沒有普通 Bot

第一張 de_manor_d 有多回合具名 Bot 換批記錄；20:39:41 進入 de_resort_d，兩隊出生點皆為 50，server maxplayers 記錄為 64。20:40:11 Warmup 結束後與後續回合均出現 `Bot replacement aborted: not enough client capacity; pending=0, bots=3, nativeTeam=3, quota=3.`，具名新增命令被本插件容量判斷提前擋住。

舊判斷採 `Max(PlayerCount, GetAllPlayers().Count()) + 40 > MaxPlayers`。SwiftlyS2 1.5.1 原生 GetPlayerCount 是統計 GetClientSteamID 回傳的非空指標；GetAllPlayers 回傳 managed 登錄集合，沒有連線狀態篩選。兩者不是目前活躍占用 slot 的可靠等價值。原 log 沒有輸出這兩個 operand，不能確定當次是哪一個偏高或各自數字，也不宣稱已由 log 證明殘留資料的來源。

23d39ab 改以有效 Controller 的 Connected 狀態計數，排除 Disconnected／NeverConnected；連線中、重連、保留與離線處理中的 Controller 仍納入。不能用 IPlayer.IsValid，因為它要求 Pawn，會漏算尚未 Spawn 的玩家。保留 MaxPlayers 與原生隊伍容量檢查，不提高上限、不加等待、不修改 AddMoreSpawnPoints。

aborted 記錄現在包含 occupiedClients、target、maxClients、reportedClients、registeredPlayers，即使 IsDebug=false 也能判讀容量比較的實際值。debug 的 clients 欄位同樣改為新的占用計數。

新增替身測試：reported count=64、40 筆已斷線登錄但僅 3 隻有效特殊 Bot 時仍補入 40 隻；另有 22 名尚未 Spawn 的 Connecting 玩家時必須因超過容量停止。64 項斷言通過，直接執行 Verify.exe 正常退出（exit code 0）。dotnet run/build 組合命令印出完成後未退出，已中止等待；專案編譯另一次正常完成，0 errors、14 個既有警告。

本次重測必須涵蓋換圖：第一張地圖跨至少兩回合 → 切到 de_resort_d → 結束 Warmup → 確認 40 普通 + 3 特殊，難度與敵方隊伍正確 → 再測下一回合及換第三張地圖。若仍 aborted，完整訊息現在會包含各項容量數值。尚未於真實 CS2 驗證新版計數，不能以替身通過代替驗收。

## 2026-12-01 使用者回歸測試結果

使用者回報已測試數回合、地圖切換後及回合開始快速 `!slay` Bot，整體符合預期，沒有再出現 Bot 數量不對或難度不符預期的狀況，並開始 Code Review。此結果更新前述等待實測的狀態；不擴大宣稱尚未回報的多人或其他 quota 設定也已驗證。
