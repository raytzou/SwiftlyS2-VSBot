# Mimic 模型切換時序處理

- 日期：2026-11-30
- 分支：`feature/model-command`
- Commit：`fix(bots): defer mimic model changes by one world update`

## 原因與實測依據

使用者以固定 A／B 模型組合重現回合重生附近的 client crash；改由 Bot Spawn 套用仍會發生。外層增加一次 NextWorldUpdate 後，使用者測試未再重現。玩家存活時反覆切換模型，包括兩名玩家在線的測試，則沒有出現相同問題。

這是根據重現測試採用的時序避開措施，不代表已確認引擎根因，也不保證 client 已完成模型、骨骼或物理資料初始化。

## 本次修改

僅在 BotModule.SetSpecialBotModel 的 Mimic 套用處增加 NextWorldUpdate。排程前捕捉 SessionId 與選定模型名稱；callback 以 SessionId 重新取得 Bot，確認有效、為 Bot、存活且 Pawn 有效，才呼叫 ModelService.SetPlayerModel。原 session 消失時直接略過，不使用舊 IPlayer 或 slot 尋找替代玩家。

保留原本 Warmup／RoundStart 入口、模型抽選規則，以及 EagleEye／Rush 套用流程。ModelService.SetPlayerModel 內原有排程與 ModelSelect.Apply 均不更動。未新增 Timer、Retry、Map Generation、除錯輸出或 Spawn 入口；其他回合設定不一起延後。

SessionId 驗證不代表同一連線中的 Pawn 世代驗證，也不是 client-ready 檢查。

## 驗證與人工測試

- `dotnet build VSBot.slnx --no-restore -v quiet` 通過：0 errors、14 個既有 Buy 選單棄用警告。diff 檢查以 cr-at-eol 接受既有 CRLF 換行；實際 client 行為仍需 server 測試。
- 用先前可重現的 A／B 組合反覆換回合，確認 Mimic 模型正確且 client 不崩潰；若暫時固定模型順序，記錄實際套用名稱，測試碼不納入提交。
- 恢復隨機模型，測試 Warmup、正常回合與快速 !slay 換回合，確認三隻特殊 Bot、出生位置及武器流程正常。
- Mimic 被移除或死亡後，待執行 callback 應略過無效／死亡 Bot，不套用到重用 slot 的其他 session。
- 回歸玩家 !models Apply／Reset 及換地圖行為。
