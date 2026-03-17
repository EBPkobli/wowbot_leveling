using System.Collections.Generic;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// A single objective line from a quest in the quest log.
    /// Parsed from GetQuestLogLeaderBoard output like "Wolves Slain: 2/10".
    /// </summary>
    public class QuestObjective
    {
        public int Index { get; set; }
        public string Description { get; set; }
        public string ObjectiveType { get; set; }
        public bool IsDone { get; set; }
        public int? CurrentProgress { get; set; }
        public int? RequiredProgress { get; set; }
    }

    /// <summary>
    /// An active quest read from the quest log in a single Lua batch scan.
    /// </summary>
    public class ActiveQuest
    {
        public int QuestLogIndex { get; set; }
        public int QuestId { get; set; }
        public string Title { get; set; }
        public int Level { get; set; }
        public QuestCompletionState CompletionState { get; set; }
        public List<QuestObjective> Objectives { get; set; } = new List<QuestObjective>();
    }

    /// <summary>
    /// Player-level snapshot data (level, XP, gold).
    /// </summary>
    public class PlayerSnapshot
    {
        public int Level { get; set; }
        public int Xp { get; set; }
        public int XpMax { get; set; }
        public int Money { get; set; }
    }

    /// <summary>
    /// Zone/position snapshot from a single Lua call.
    /// </summary>
    public class ZoneSnapshot
    {
        public string Zone { get; set; }
        public string SubZone { get; set; }
        public float MapX { get; set; }
        public float MapY { get; set; }
    }

    /// <summary>
    /// Complete runtime quest/player state captured in a small number of Lua batch calls.
    /// Replaces hundreds of individual LuaCallWithResult calls.
    /// </summary>
    public class QuestRuntimeState
    {
        public List<ActiveQuest> ActiveQuests { get; set; } = new List<ActiveQuest>();
        public HashSet<int> CompletedQuestIds { get; set; } = new HashSet<int>();
        public HashSet<int> QuestLogIds { get; set; } = new HashSet<int>();
        public PlayerSnapshot Player { get; set; } = new PlayerSnapshot();
        public ZoneSnapshot Zone { get; set; } = new ZoneSnapshot();

        /// <summary>Check if a quest ID is currently in the quest log.</summary>
        public bool IsQuestInLog(int questId) => QuestLogIds.Contains(questId);

        /// <summary>Check if a quest ID has been completed (turned in historically).</summary>
        public bool IsQuestCompleted(int questId) => CompletedQuestIds.Contains(questId);

        /// <summary>Find an active quest by ID, or null if not in the log.</summary>
        public ActiveQuest GetActiveQuest(int questId)
        {
            for (var i = 0; i < ActiveQuests.Count; i++)
            {
                if (ActiveQuests[i].QuestId == questId)
                    return ActiveQuests[i];
            }
            return null;
        }

        /// <summary>Check if all objectives of a quest are done (or quest is flagged complete).</summary>
        public bool AreAllObjectivesComplete(int questId)
        {
            var quest = GetActiveQuest(questId);
            if (quest == null)
                return IsQuestCompleted(questId);

            if (quest.CompletionState == QuestCompletionState.Complete)
                return true;

            if (quest.Objectives.Count == 0)
                return false;

            for (var i = 0; i < quest.Objectives.Count; i++)
            {
                if (!quest.Objectives[i].IsDone)
                    return false;
            }
            return true;
        }

        /// <summary>Check if a specific objective of a quest is done.</summary>
        public bool IsObjectiveComplete(int questId, int objectiveIndex)
        {
            if (IsQuestCompleted(questId))
                return true;

            var quest = GetActiveQuest(questId);
            if (quest == null)
                return false;

            if (quest.CompletionState == QuestCompletionState.Complete)
                return true;

            for (var i = 0; i < quest.Objectives.Count; i++)
            {
                if (quest.Objectives[i].Index == objectiveIndex)
                    return quest.Objectives[i].IsDone;
            }
            return false;
        }
    }
}
