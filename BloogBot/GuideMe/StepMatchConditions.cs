using System.Collections.Generic;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Machine-readable conditions derived from a GuideStep's quest actions
    /// and the guide's sequential context. Used for score-based resume matching.
    /// </summary>
    public class StepMatchConditions
    {
        /// <summary>Quest IDs that must be completed before this step is relevant.</summary>
        public List<int> RequiredCompletedQuestIds { get; set; } = new List<int>();

        /// <summary>Quest IDs that should be in the quest log for this step.</summary>
        public List<int> RequiredActiveQuestIds { get; set; } = new List<int>();

        /// <summary>Quest IDs that must NOT be completed yet (quest is still needed).</summary>
        public List<int> RequiredNotCompletedQuestIds { get; set; } = new List<int>();

        /// <summary>Objective-level matchers for finer scoring.</summary>
        public List<ObjectiveMatcher> ObjectiveMatchers { get; set; } = new List<ObjectiveMatcher>();

        /// <summary>Minimum player level required.</summary>
        public int MinPlayerLevel { get; set; }

        /// <summary>Expected zone name (optional).</summary>
        public string ExpectedZone { get; set; }
    }

    /// <summary>
    /// Matches a specific quest objective for scoring.
    /// </summary>
    public class ObjectiveMatcher
    {
        public int QuestId { get; set; }
        public int ObjectiveIndex { get; set; }  // 1-based, 0 = all objectives
        public bool? MustBeDone { get; set; }    // true = done, false = not done, null = don't care
    }
}
