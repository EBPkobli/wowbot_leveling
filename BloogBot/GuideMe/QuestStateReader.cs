using BloogBot.Game;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Reads the full quest runtime state from the WoW client using batched Lua calls.
    /// Replaces hundreds of individual LuaCallWithResult calls with 2-3 batch operations.
    /// </summary>
    public static class QuestStateReader
    {
        static readonly Regex ProgressRegex = new Regex(@"(\d+)/(\d+)$", RegexOptions.Compiled);

        /// <summary>
        /// Captures the complete quest runtime state in minimal Lua calls.
        /// Must be called from the main thread (or via ThreadSynchronizer).
        /// </summary>
        public static QuestRuntimeState CaptureState()
        {
            var state = new QuestRuntimeState();

            CaptureActiveQuests(state);
            CaptureCompletedQuests(state);
            CapturePlayerAndZone(state);

            return state;
        }

        /// <summary>
        /// Captures only completed quest IDs using a single batched Lua call.
        /// Returns the set of completed quest IDs.
        /// </summary>
        public static HashSet<int> CaptureCompletedQuestIds()
        {
            var ids = new HashSet<int>();
            try
            {
                var result = Functions.LuaCallWithResult(@"
                    local ids = {}
                    local completed = GetQuestsCompleted and GetQuestsCompleted()
                    if completed then
                        for qid, done in pairs(completed) do
                            if done then
                                ids[#ids+1] = tostring(qid)
                            end
                        end
                    end
                    {0} = table.concat(ids, ',')
                ");

                if (result.Length > 0 && !string.IsNullOrEmpty(result[0]))
                    ParseCommaSeparatedIds(result[0], ids);
            }
            catch (Exception e)
            {
                Logger.Log($"QuestStateReader.CaptureCompletedQuestIds failed: {e.Message}");
            }
            return ids;
        }

        /// <summary>
        /// Captures active quests + objectives in a single Lua call.
        /// Data is serialized as a delimited string and parsed in C#.
        /// </summary>
        static void CaptureActiveQuests(QuestRuntimeState state)
        {
            try
            {
                // Single Lua call that scans entire quest log and returns serialized data.
                // Format: each quest on a new line as "Q:logIdx;questId;title;level;completeFlag;obj1~obj2~..."
                // Each objective: "objIdx|desc|type|done|cur|req"
                var result = Functions.LuaCallWithResult(@"
                    local parts = {}
                    local numEntries = GetNumQuestLogEntries()
                    for i = 1, numEntries do
                        local title, level, _, isHeader, _, isComplete, _, questID = GetQuestLogTitle(i)
                        if not isHeader and questID and questID > 0 then
                            local cFlag = '0'
                            if isComplete == 1 then cFlag = '1'
                            elseif isComplete == -1 then cFlag = '-1' end

                            local objParts = {}
                            local objCount = GetNumQuestLeaderBoards(i) or 0
                            for j = 1, objCount do
                                local desc, objType, done = GetQuestLogLeaderBoard(j, i)
                                desc = desc or ''
                                objType = objType or ''
                                local cur, req = '', ''
                                local c, r = desc:match('(%d+)/(%d+)')
                                if c then cur = c; req = r end
                                local dFlag = done and '1' or '0'
                                objParts[#objParts+1] = j..'|'..desc..'|'..objType..'|'..dFlag..'|'..cur..'|'..req
                            end

                            parts[#parts+1] = 'Q:'..i..';'..questID..';'..(title or '')..';'..(level or 0)..';'..cFlag..';'..table.concat(objParts, '~')
                        end
                    end
                    {0} = table.concat(parts, '\n')
                ");

                if (result.Length > 0 && !string.IsNullOrEmpty(result[0]))
                    ParseActiveQuestsData(result[0], state);
            }
            catch (Exception e)
            {
                Logger.Log($"QuestStateReader.CaptureActiveQuests failed: {e.Message}");
            }
        }

        /// <summary>
        /// Captures completed quest IDs in a single Lua call.
        /// Also checks IsQuestFlaggedCompleted for any active quests found.
        /// </summary>
        static void CaptureCompletedQuests(QuestRuntimeState state)
        {
            state.CompletedQuestIds = CaptureCompletedQuestIds();
        }

        /// <summary>
        /// Captures player level, XP, money, and zone info in a single Lua call.
        /// Uses all available {0}-{7} placeholders.
        /// </summary>
        static void CapturePlayerAndZone(QuestRuntimeState state)
        {
            try
            {
                var result = Functions.LuaCallWithResult(@"
                    {0} = UnitLevel('player') or 0
                    {1} = UnitXP('player') or 0
                    {2} = UnitXPMax('player') or 0
                    {3} = GetMoney() or 0
                    SetMapToCurrentZone()
                    local px, py = GetPlayerMapPosition('player')
                    {4} = GetRealZoneText() or ''
                    {5} = GetSubZoneText() or ''
                    {6} = px or 0
                    {7} = py or 0
                ");

                if (result.Length >= 4)
                {
                    state.Player.Level = ParseInt(result[0]);
                    state.Player.Xp = ParseInt(result[1]);
                    state.Player.XpMax = ParseInt(result[2]);
                    state.Player.Money = ParseInt(result[3]);
                }

                if (result.Length >= 8)
                {
                    state.Zone.Zone = result[4] ?? "";
                    state.Zone.SubZone = result[5] ?? "";
                    state.Zone.MapX = ParseFloat(result[6]);
                    state.Zone.MapY = ParseFloat(result[7]);
                }
            }
            catch (Exception e)
            {
                Logger.Log($"QuestStateReader.CapturePlayerAndZone failed: {e.Message}");
            }
        }

        /// <summary>
        /// Checks if a specific quest is flagged as completed on the server.
        /// Single Lua call per quest — use sparingly or batch via CaptureCompletedQuestIds.
        /// </summary>
        public static bool IsQuestFlaggedCompleted(int questId)
        {
            try
            {
                var result = Functions.LuaCallWithResult(
                    $"{{0}} = IsQuestFlaggedCompleted({questId}) and '1' or '0'");
                return result.Length > 0 && result[0] == "1";
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Gets the current count of an item in the player's inventory.
        /// Single Lua call.
        /// </summary>
        public static int GetItemCount(int itemId)
        {
            try
            {
                var result = Functions.LuaCallWithResult(
                    $"{{0}} = GetItemCount({itemId}) or 0");
                return result.Length > 0 ? ParseInt(result[0]) : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Gets the current count of an item, optionally including bank.
        /// </summary>
        public static int GetItemCount(int itemId, bool includeBank)
        {
            try
            {
                var result = Functions.LuaCallWithResult(
                    $"{{0}} = GetItemCount({itemId}, {(includeBank ? "true" : "false")}) or 0");
                return result.Length > 0 ? ParseInt(result[0]) : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Gets the player's current money in copper.
        /// </summary>
        public static int GetMoney()
        {
            try
            {
                var result = Functions.LuaCallWithResult("{0} = GetMoney() or 0");
                return result.Length > 0 ? ParseInt(result[0]) : 0;
            }
            catch
            {
                return 0;
            }
        }

        #region Parsing helpers

        static void ParseActiveQuestsData(string data, QuestRuntimeState state)
        {
            // data format: lines separated by \n
            // each line: "Q:logIdx;questId;title;level;completeFlag;obj1~obj2~..."
            // each obj: "objIdx|desc|type|done|cur|req"

            var lines = data.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (string.IsNullOrEmpty(line) || !line.StartsWith("Q:"))
                    continue;

                var questData = line.Substring(2); // remove "Q:"
                var parts = questData.Split(';');
                if (parts.Length < 5)
                    continue;

                var quest = new ActiveQuest
                {
                    QuestLogIndex = ParseInt(parts[0]),
                    QuestId = ParseInt(parts[1]),
                    Title = parts[2],
                    Level = ParseInt(parts[3]),
                    CompletionState = ParseCompletionState(parts[4])
                };

                state.QuestLogIds.Add(quest.QuestId);

                // Parse objectives if present (parts[5])
                if (parts.Length > 5 && !string.IsNullOrEmpty(parts[5]))
                {
                    var objEntries = parts[5].Split('~');
                    for (var j = 0; j < objEntries.Length; j++)
                    {
                        var objParts = objEntries[j].Split('|');
                        if (objParts.Length < 4)
                            continue;

                        var objective = new QuestObjective
                        {
                            Index = ParseInt(objParts[0]),
                            Description = objParts[1],
                            ObjectiveType = objParts[2],
                            IsDone = objParts[3] == "1"
                        };

                        // Parse numeric progress if available
                        if (objParts.Length >= 6)
                        {
                            if (!string.IsNullOrEmpty(objParts[4]) && int.TryParse(objParts[4], out var cur))
                                objective.CurrentProgress = cur;
                            if (!string.IsNullOrEmpty(objParts[5]) && int.TryParse(objParts[5], out var req))
                                objective.RequiredProgress = req;
                        }

                        // If Lua didn't parse progress, try C# regex fallback
                        if (!objective.CurrentProgress.HasValue && !string.IsNullOrEmpty(objective.Description))
                        {
                            var match = ProgressRegex.Match(objective.Description);
                            if (match.Success)
                            {
                                objective.CurrentProgress = int.Parse(match.Groups[1].Value);
                                objective.RequiredProgress = int.Parse(match.Groups[2].Value);
                            }
                        }

                        // If progress shows cur >= req, mark as done even if the flag wasn't set
                        if (objective.CurrentProgress.HasValue && objective.RequiredProgress.HasValue &&
                            objective.CurrentProgress.Value >= objective.RequiredProgress.Value)
                        {
                            objective.IsDone = true;
                        }

                        quest.Objectives.Add(objective);
                    }
                }

                state.ActiveQuests.Add(quest);
            }
        }

        static void ParseCommaSeparatedIds(string data, HashSet<int> target)
        {
            var parts = data.Split(',');
            for (var i = 0; i < parts.Length; i++)
            {
                if (int.TryParse(parts[i].Trim(), out var id) && id > 0)
                    target.Add(id);
            }
        }

        static QuestCompletionState ParseCompletionState(string value)
        {
            if (value == "1") return QuestCompletionState.Complete;
            if (value == "-1") return QuestCompletionState.Failed;
            return QuestCompletionState.InProgress;
        }

        static int ParseInt(string value)
        {
            if (int.TryParse(value, out var result))
                return result;
            // Handle float strings like "1.0" from Lua
            if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d))
                return (int)d;
            return 0;
        }

        static float ParseFloat(string value)
        {
            if (float.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var result))
                return result;
            return 0f;
        }

        #endregion
    }
}
