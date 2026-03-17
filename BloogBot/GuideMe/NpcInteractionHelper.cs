using System;
using BloogBot.Game;
using BloogBot.Game.Enums;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Lua-based helpers for NPC quest dialog interaction.
    /// Consolidates panel detection and reward selection into batch Lua calls.
    /// </summary>
    static class NpcInteractionHelper
    {
        internal enum QuestPanel
        {
            None,
            Gossip,
            Detail,
            Progress,
            Reward
        }

        /// <summary>
        /// Detect which quest-related panel is currently visible. Single Lua call.
        /// Priority: Reward > Progress > Detail > Gossip.
        /// </summary>
        internal static QuestPanel DetectActivePanel()
        {
            try
            {
                var r = Functions.LuaCallWithResult(@"
                    local g = (GossipFrame and GossipFrame:IsVisible()) and '1' or '0'
                    local d = (QuestFrameDetailPanel and QuestFrameDetailPanel:IsVisible()) and '1' or '0'
                    local p = (QuestFrameProgressPanel and QuestFrameProgressPanel:IsVisible()) and '1' or '0'
                    local r = (QuestFrameRewardPanel and QuestFrameRewardPanel:IsVisible()) and '1' or '0'
                    {0} = g; {1} = d; {2} = p; {3} = r
                ");

                if (r.Length < 4) return QuestPanel.None;

                if (r[3] == "1") return QuestPanel.Reward;
                if (r[2] == "1") return QuestPanel.Progress;
                if (r[1] == "1") return QuestPanel.Detail;
                if (r[0] == "1") return QuestPanel.Gossip;

                return QuestPanel.None;
            }
            catch
            {
                return QuestPanel.None;
            }
        }

        /// <summary>
        /// Select the best quest reward in a single batch Lua call.
        /// Evaluates all choices server-side by class armor preference + sell price.
        /// </summary>
        internal static void SelectBestRewardBatch(Class playerClass, Action<string> log)
        {
            try
            {
                string desiredArmor = (GetDesiredArmorType(playerClass) ?? "").ToLowerInvariant();

                var result = Functions.LuaCallWithResult($@"
                    local n = GetNumQuestChoices()
                    if not n or n <= 1 then
                        GetQuestReward(1)
                        {{0}} = '1'
                        {{1}} = tostring(n or 0)
                        {{2}} = '0'
                        {{3}} = '0'
                        return
                    end
                    local desired = '{desiredArmor}'
                    local bestIdx = 1
                    local bestScore = -1
                    local bestPrice = 0
                    for i = 1, n do
                        local link = GetQuestItemLink('choice', i)
                        local score = 0
                        local price = 0
                        if link then
                            local _,_,_,_,_,_,sub,_,loc,_,sp = GetItemInfo(link)
                            price = sp or 0
                            local equippable = loc and loc ~= ''
                            if equippable and desired ~= '' and sub and string.lower(sub) == desired then
                                score = 200
                            elseif equippable then
                                score = 100
                            end
                        end
                        if score > bestScore or (score == bestScore and price > bestPrice) then
                            bestScore = score
                            bestPrice = price
                            bestIdx = i
                        end
                    end
                    GetQuestReward(bestIdx)
                    {{0}} = tostring(bestIdx)
                    {{1}} = tostring(n)
                    {{2}} = tostring(bestScore)
                    {{3}} = tostring(bestPrice)
                ");

                int chosenIndex = 1, numChoices = 0, score = 0, price = 0;
                if (result.Length > 0) int.TryParse(result[0], out chosenIndex);
                if (result.Length > 1) int.TryParse(result[1], out numChoices);
                if (result.Length > 2) int.TryParse(result[2], out score);
                if (result.Length > 3) int.TryParse(result[3], out price);

                log?.Invoke($"[GuideMe] Quest reward: picked {chosenIndex}/{numChoices} (score={score}, value={price})");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[GuideMe] Quest reward batch failed: {ex.Message}, picking choice 1");
                Functions.LuaCall("GetQuestReward(1)");
            }
        }

        static string GetDesiredArmorType(Class playerClass)
        {
            switch (playerClass)
            {
                case Class.Mage:
                case Class.Priest:
                case Class.Warlock:
                    return "Cloth";
                case Class.Druid:
                case Class.Rogue:
                    return "Leather";
                case Class.Hunter:
                case Class.Shaman:
                    return "Mail";
                case Class.Paladin:
                case Class.Warrior:
                    return "Mail";
                default:
                    return null;
            }
        }
    }
}
