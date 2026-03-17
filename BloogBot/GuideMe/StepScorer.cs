namespace BloogBot.GuideMe
{
    /// <summary>
    /// Scores a GuideStep against a QuestRuntimeState using the step's MatchConditions.
    /// Returns validity and a numeric score for ranking candidate resume steps.
    /// 
    /// Scoring weights (from quest_api_335a_agent_guide):
    ///   Strong:  completed quest prerequisites (+20), active quest presence (+25),
    ///            objective text/progress match (+30), done-state match (+15)
    ///   Medium:  zone match (+10), level match (+5)
    ///   Penalty: objective done-state mismatch (-10)
    /// </summary>
    public static class StepScorer
    {
        public struct ScoreResult
        {
            public bool Valid;
            public int Score;
            public string Reason;
        }

        /// <summary>
        /// Score a step against the current runtime state.
        /// Invalid steps (missing hard requirements) get Valid=false.
        /// </summary>
        public static ScoreResult Score(GuideStep step, QuestRuntimeState state)
        {
            if (step == null || state == null)
                return new ScoreResult { Valid = false, Score = 0, Reason = "null input" };

            var conditions = step.MatchConditions;
            if (conditions == null)
                return new ScoreResult { Valid = true, Score = 0, Reason = "no conditions" };

            var score = 0;

            // --- Level gate ---
            if (conditions.MinPlayerLevel > 0)
            {
                if (state.Player.Level < conditions.MinPlayerLevel)
                    return new ScoreResult { Valid = false, Score = 0, Reason = $"level {state.Player.Level} < {conditions.MinPlayerLevel}" };
                score += 5;
            }

            // --- Required completed quests (hard requirement) ---
            foreach (var qid in conditions.RequiredCompletedQuestIds)
            {
                if (state.IsQuestCompleted(qid))
                    score += 20;
                else
                    return new ScoreResult { Valid = false, Score = score, Reason = $"quest {qid} not completed" };
            }

            // --- Required active quests (hard requirement) ---
            foreach (var qid in conditions.RequiredActiveQuestIds)
            {
                if (state.IsQuestInLog(qid))
                    score += 25;
                else if (state.IsQuestCompleted(qid))
                    score += 10; // quest already done — step might be past this point
                else
                    return new ScoreResult { Valid = false, Score = score, Reason = $"quest {qid} not in log" };
            }

            // --- Required not-completed quests ---
            foreach (var qid in conditions.RequiredNotCompletedQuestIds)
            {
                if (state.IsQuestCompleted(qid))
                    return new ScoreResult { Valid = false, Score = score, Reason = $"quest {qid} already completed" };
                if (!state.IsQuestInLog(qid))
                    score += 5; // quest not accepted yet — this accept step is relevant
                else
                    score += 2; // already in log — maybe a multi-accept step
            }

            // --- Objective matchers ---
            foreach (var matcher in conditions.ObjectiveMatchers)
            {
                var quest = state.GetActiveQuest(matcher.QuestId);
                if (quest == null)
                    continue; // quest not in log, already penalized above

                if (matcher.ObjectiveIndex > 0)
                {
                    // Specific objective
                    var isDone = state.IsObjectiveComplete(matcher.QuestId, matcher.ObjectiveIndex);
                    score += 30; // matched an objective to check

                    if (matcher.MustBeDone.HasValue)
                    {
                        if (isDone == matcher.MustBeDone.Value)
                            score += 15;
                        else
                            score -= 10;
                    }
                }
                else
                {
                    // All objectives
                    var allDone = state.AreAllObjectivesComplete(matcher.QuestId);
                    score += 30;

                    if (matcher.MustBeDone.HasValue)
                    {
                        if (allDone == matcher.MustBeDone.Value)
                            score += 15;
                        else
                            score -= 10;
                    }
                }
            }

            // --- Zone match (medium signal) ---
            if (!string.IsNullOrEmpty(conditions.ExpectedZone) &&
                !string.IsNullOrEmpty(state.Zone?.Zone))
            {
                if (string.Equals(conditions.ExpectedZone, state.Zone.Zone, System.StringComparison.OrdinalIgnoreCase))
                    score += 10;
            }

            return new ScoreResult { Valid = true, Score = score, Reason = "ok" };
        }
    }
}
