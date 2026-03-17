using System.Collections.Generic;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Builds StepMatchConditions for each GuideStep by analyzing the sequential
    /// quest flow: which quests are accepted before, which are turned in, etc.
    /// Call BuildAll() after parsing a guide to populate each step's MatchConditions.
    /// </summary>
    public static class StepMatchConditionsBuilder
    {
        /// <summary>
        /// Populates MatchConditions on every step in the list.
        /// Must be called after parsing, before resume matching.
        /// </summary>
        public static void BuildAll(IList<GuideStep> steps)
        {
            if (steps == null || steps.Count == 0)
                return;

            // Track cumulative quest state as we walk the guide sequentially
            var acceptedSoFar = new HashSet<int>();    // quests accepted by earlier steps
            var turnedInSoFar = new HashSet<int>();    // quests turned in by earlier steps

            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step == null)
                    continue;

                var conditions = new StepMatchConditions();

                // Level requirement
                if (step.RequiredLevel > 0)
                    conditions.MinPlayerLevel = step.RequiredLevel;

                // Zone from first waypoint
                if (step.Waypoints.Count > 0 && !string.IsNullOrEmpty(step.Waypoints[0].Zone))
                    conditions.ExpectedZone = step.Waypoints[0].Zone;

                foreach (var qa in step.QuestActions)
                {
                    if (qa.QuestId <= 0)
                        continue;

                    switch (qa.Action)
                    {
                        case "accept":
                            // To accept a quest, it must not be completed and not already in log
                            conditions.RequiredNotCompletedQuestIds.Add(qa.QuestId);
                            break;

                        case "turnin":
                            // To turn in, quest should be in log (active) and all objectives complete
                            conditions.RequiredActiveQuestIds.Add(qa.QuestId);
                            conditions.ObjectiveMatchers.Add(new ObjectiveMatcher
                            {
                                QuestId = qa.QuestId,
                                ObjectiveIndex = 0, // all objectives
                                MustBeDone = true
                            });
                            // All quests turned in before this step are prerequisites
                            foreach (var prevTurnIn in turnedInSoFar)
                            {
                                if (!conditions.RequiredCompletedQuestIds.Contains(prevTurnIn))
                                    conditions.RequiredCompletedQuestIds.Add(prevTurnIn);
                            }
                            break;

                        case "complete":
                            // Working on objectives — quest must be active, objective not done yet
                            conditions.RequiredActiveQuestIds.Add(qa.QuestId);
                            conditions.ObjectiveMatchers.Add(new ObjectiveMatcher
                            {
                                QuestId = qa.QuestId,
                                ObjectiveIndex = qa.ObjectiveIndex,
                                MustBeDone = false
                            });
                            break;
                    }
                }

                // Waypoints bound to quest objectives
                foreach (var wp in step.Waypoints)
                {
                    if (wp.QuestId > 0 && wp.ObjectiveIndex > 0)
                    {
                        if (!conditions.RequiredActiveQuestIds.Contains(wp.QuestId))
                            conditions.RequiredActiveQuestIds.Add(wp.QuestId);

                        conditions.ObjectiveMatchers.Add(new ObjectiveMatcher
                        {
                            QuestId = wp.QuestId,
                            ObjectiveIndex = wp.ObjectiveIndex,
                            MustBeDone = false
                        });
                    }
                }

                // Collect items bound to quests
                foreach (var ci in step.CollectItems)
                {
                    if (ci.QuestId > 0)
                    {
                        if (!conditions.RequiredActiveQuestIds.Contains(ci.QuestId))
                            conditions.RequiredActiveQuestIds.Add(ci.QuestId);
                    }
                }

                step.MatchConditions = conditions;

                // Update cumulative tracking for subsequent steps
                foreach (var qa in step.QuestActions)
                {
                    if (qa.QuestId <= 0)
                        continue;

                    if (qa.Action == "accept")
                        acceptedSoFar.Add(qa.QuestId);
                    else if (qa.Action == "turnin")
                    {
                        acceptedSoFar.Remove(qa.QuestId);
                        turnedInSoFar.Add(qa.QuestId);
                    }
                }
            }
        }
    }
}
