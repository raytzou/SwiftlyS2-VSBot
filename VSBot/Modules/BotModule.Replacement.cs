using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;
using VSBot.Classes;

namespace VSBot.Modules
{
    // Flow and maintenance guide: VSBot/Docs/BotReplacementFlow.md (repository-relative).
    public partial class BotModule
    {
        private BotReplacement? _replacement;

        private void ReplaceNormalBots()
        {
            if (!_mapActive) return;
            if (_replacement is not null)
            {
                _logger.LogWarning("Bot replacement already pending; ignoring duplicate request.");
                return;
            }

            var bots = _core.PlayerManager.GetBots().Where(bot => bot.IsValid).ToList();
            if (!AreSpecialBotsAdded())
            {
                _logger.LogWarning("Bot replacement skipped: the three special bots must be present.");
                return;
            }
            var count = _config.CurrentValue.BotQuota - BotProfile.Special.Count;
            if (count < 0 || count > _core.PlayerManager.MaxPlayers - BotProfile.Special.Count)
            {
                _logger.LogWarning("Bot replacement skipped: BotQuota {Quota} exceeds supported capacity or is below the special bot count.", _config.CurrentValue.BotQuota);
                return;
            }

            var normal = bots.Where(bot => NormalBotNameRegex.IsMatch(bot.Name)).ToList();
            var batch = new BotReplacement
            {
                OriginalNormalBotSessionIds = normal.Select(bot => bot.SessionId).ToHashSet(),
                AwaitingDisconnectBotSessionIds = normal.Select(bot => bot.SessionId).ToHashSet(),
                SpecialSessions = bots.Where(bot => BotProfile.Special.Values.Contains(bot.Name))
                    .ToDictionary(bot => bot.SessionId, bot => bot.Name),
                Names = Enumerable.Range(1, count)
                    .Select(i => $"[{BotProfile.Grade[_level]}]{BotProfile.NameGroup.Keys.ElementAt(_level)}#{i:D2}").ToArray(),
                Difficulty = _level switch
                {
                    0 => BotProfile.Difficulty.easy,
                    1 or 2 => BotProfile.Difficulty.normal,
                    3 or 4 => BotProfile.Difficulty.hard,
                    _ => BotProfile.Difficulty.expert
                },
                Team = _gameStateService.HumanTeam == Team.CT ? Team.T : Team.CT
            };
            _replacement = batch;
            LogReplacement("remove", batch);
            // Do not lower quota before removal. Each native disconnect notification lowers
            // it synchronously, before the engine can refill that now-vacant slot.
            foreach (var sessionId in batch.OriginalNormalBotSessionIds)
            {
                var bot = _core.PlayerManager.GetPlayerFromSessionId(sessionId);
                if (bot is not { IsValid: true, IsFakeClient: true })
                {
                    batch.AwaitingDisconnectBotSessionIds.Remove(sessionId);
                    continue;
                }
                _core.Engine.ExecuteCommand($"kick \"{bot.Name}\"");
            }
            if (batch.OriginalNormalBotSessionIds.Count == 0 || batch.AwaitingDisconnectBotSessionIds.Count == 0)
                QueueReplacement(batch);
        }

        public void OnBotDisconnect(ulong sessionId)
        {
            var batch = _replacement;
            if (batch is null || !batch.AwaitingDisconnectBotSessionIds.Remove(sessionId)) return;
            // ExecuteCommand queues a console command: using it here leaves a refill window.
            // Native ClientDisconnect has already returned, so this departing bot is no longer
            // part of the desired population. Duplicate/unrelated notifications do not change quota.
            _core.ConVar.Find<int>("bot_quota")!.Value = batch.SpecialSessions.Count + batch.AwaitingDisconnectBotSessionIds.Count;
            if (batch.AwaitingDisconnectBotSessionIds.Count == 0) QueueReplacement(batch);
        }

        private void QueueReplacement(BotReplacement batch)
        {
            if (batch.CompletionQueued) return;
            batch.CompletionQueued = true;
            // Leave the native disconnect hook and Swiftly's session-unregistration stack.
            NextMapWorldUpdate(() => TryCompleteNormalBotReplacement(batch));
        }

        private void TryCompleteNormalBotReplacement(BotReplacement batch)
        {
            if (!ReferenceEquals(_replacement, batch)) return;
            LogReplacement("check", batch);
            var bots = _core.PlayerManager.GetBots().Where(bot => bot.IsValid).ToList();
            var rules = _core.EntitySystem.GetGameRules();
            var teamCount = rules is null ? -1 : batch.Team == Team.CT ? rules.NumCT : rules.NumTerrorist;
            var clients = CountOccupiedClients();
            var maxClients = _core.PlayerManager.MaxPlayers;

            string? failure = null;
            if (batch.OriginalNormalBotSessionIds.Any(id => _core.PlayerManager.GetPlayerFromSessionId(id) is not null))
                failure = "old sessions are still registered";
            else if (bots.Count != batch.SpecialSessions.Count || batch.SpecialSessions.Any(pair =>
                         !bots.Any(bot => bot.SessionId == pair.Key && bot.Name == pair.Value)))
                failure = "retained special sessions changed or unexpected bots appeared";
            else if (rules is null)
                failure = "game rules are unavailable";
            else if (clients + batch.Names.Length > maxClients)
                failure = "not enough client capacity";
            else
            {
                // Native team counters can differ from the managed player list after disconnect
                // (observed 4 vs 3). Use the engine count for capacity, not as a readiness equality.
                var capacity = batch.Team == Team.CT
                    ? Math.Min(rules.SpawnPointCount_CT, rules.MaxNumCTs)
                    : Math.Min(rules.SpawnPointCount_Terrorist, rules.MaxNumTerrorists);
                if (teamCount + batch.Names.Length > capacity) failure = "not enough native team capacity";
            }

            if (failure is not null)
            {
                _replacement = null;
                _logger.LogWarning("Bot replacement aborted: {Reason}; pending={Pending}, bots={Bots}, nativeTeam={TeamCount}, quota={Quota}, occupiedClients={Clients}, target={Target}, maxClients={Max}, reportedClients={Reported}, registeredPlayers={Registered}.",
                    failure, batch.AwaitingDisconnectBotSessionIds.Count, bots.Count, teamCount, _core.ConVar.FindAsString("bot_quota")?.ValueAsString,
                    clients, batch.Names.Length, maxClients, _core.PlayerManager.PlayerCount, _core.PlayerManager.GetAllPlayers().Count());
                return;
            }

            try
            {
                _core.ConVar.Find<int>("bot_quota")!.Value = bots.Count;
                var team = batch.Team == Team.CT ? "ct" : "t";
                foreach (var name in batch.Names)
                    _core.Engine.ExecuteCommand($"bot_add_{team} {batch.Difficulty} \"{name}\"");

                // ServerCommand is buffered. Keep this batch pending until the next world
                // update so verification observes processed commands, not just queued requests.
                NextMapWorldUpdate(() => VerifyNormalBotReplacement(batch));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Bot replacement failed while adding named bots; no automatic retry scheduled.");
                _replacement = null;
            }
        }

        private void VerifyNormalBotReplacement(BotReplacement batch)
        {
            if (!ReferenceEquals(_replacement, batch)) return;
            _replacement = null;
            var bots = _core.PlayerManager.GetBots().Where(bot => bot.IsValid).ToList();
            var named = batch.Names.Count(name => bots.Count(bot => bot.Name == name
                && bot.Controller.TeamNum == (byte)batch.Team) == 1);
            var specials = batch.SpecialSessions.Count(pair => bots.Any(bot =>
                bot.SessionId == pair.Key && bot.Name == pair.Value));
            var quota = _core.ConVar.Find<int>("bot_quota")!.Value;
            LogReplacement("added", batch);
            if (named != batch.Names.Length || specials != batch.SpecialSessions.Count
                || bots.Count != batch.Names.Length + batch.SpecialSessions.Count || quota != bots.Count)
                _logger.LogWarning("Bot replacement incomplete: named bots on target team={Actual}/{Expected}, retained specials={Specials}/{ExpectedSpecials}, total={Total}, quota={Quota}. No automatic refill scheduled.",
                    named, batch.Names.Length, specials, batch.SpecialSessions.Count, bots.Count, quota);
        }

        private int CountOccupiedClients() => _core.PlayerManager.GetAllPlayers().Count(player =>
        {
            // PlayerCount counts SteamID pointers; the managed registry can include inactive
            // entries. Neither is an occupied-slot count after a map transition. Do not use
            // IPlayer.IsValid here either: joining/spectating clients need not have a pawn.
            var controller = player.Controller;
            return controller.IsValid && controller.Connected is not
                (PlayerConnectedState.Disconnected or PlayerConnectedState.NeverConnected);
        });

        private void LogReplacement(string stage, BotReplacement batch)
        {
            if (!_config.CurrentValue.IsDebug) return;
            var rules = _core.EntitySystem.GetGameRules();
            _logger.LogInformation("Bot replacement {Stage}: target={Target}, pending={Pending}, bots={Bots}, clients={Clients}, quota={Quota}, CT={CT}/{CTSpawns}/{CTMax}, T={T}/{TSpawns}/{TMax}.",
                stage, batch.Names.Length, batch.AwaitingDisconnectBotSessionIds.Count, _core.PlayerManager.GetBots().Count(),
                CountOccupiedClients(), _core.ConVar.FindAsString("bot_quota")?.ValueAsString,
                rules?.NumCT, rules?.SpawnPointCount_CT, rules?.MaxNumCTs,
                rules?.NumTerrorist, rules?.SpawnPointCount_Terrorist, rules?.MaxNumTerrorists);
        }
    }

    /// <summary>
    /// Stores the target snapshot and progress of one normal bot replacement batch.
    /// Reference identity lets deferred callbacks verify that the batch is still current.
    /// </summary>
    internal sealed class BotReplacement
    {
        /// <summary>
        /// Complete snapshot of old normal bot session IDs, retained to verify that all have been unregistered before adding bots.
        /// </summary>
        public required HashSet<ulong> OriginalNormalBotSessionIds { get; init; }

        /// <summary>
        /// Old sessions still awaiting disconnect confirmation, stored separately from OriginalNormalBotSessionIds.
        /// Removing each session updates quota and determines when replacement can be queued.
        /// </summary>
        public required HashSet<ulong> AwaitingDisconnectBotSessionIds { get; init; }

        /// <summary>
        /// Snapshot of special bot session IDs and names, used to calculate quota and verify that the original special bots remain.
        /// </summary>
        public required Dictionary<ulong, string> SpecialSessions { get; init; }

        /// <summary>
        /// Snapshot of target normal bot names, used for named additions and verification; its length defines the target count.
        /// </summary>
        public required string[] Names { get; init; }

        /// <summary>
        /// Difficulty captured when the batch is created, so deferred additions retain the intended difficulty.
        /// </summary>
        public required BotProfile.Difficulty Difficulty { get; init; }

        /// <summary>
        /// Target enemy team captured for this batch, shared by capacity checks, addition commands and result verification.
        /// </summary>
        public required Team Team { get; init; }

        /// <summary>
        /// Indicates whether the replacement check has been queued, preventing duplicate scheduling
        /// from the final disconnect notification and the end of the kick loop.
        /// </summary>
        public bool CompletionQueued { get; set; }
    }
}
