using System.Collections.Generic;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Resolves the best guide step to resume from using score-based matching.
    /// Scores all steps against the live QuestRuntimeState and picks the best
    /// valid candidate above a confidence threshold.
    /// </summary>
    public static class ScoreBasedResumeResolver
    {
        const int ConfidenceThreshold = 40;

        public struct CandidateStep
        {
            public int StepIndex;
            public int Score;
            public string Reason;
        }

        /// <summary>
        /// Find the best step to resume from, using score-based matching.
        /// Returns a GuideResumePoint compatible with the existing system.
        /// </summary>
        public static GuideResumePoint Resolve(IReadOnlyList<GuideStep> steps, QuestRuntimeState state)
        {
            if (steps == null || steps.Count == 0)
            {
                return new GuideResumePoint
                {
                    StartIndex = 0,
                    Reason = "Guide is empty."
                };
            }

            var candidates = new List<CandidateStep>();

            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step?.MatchConditions == null)
                    continue;

                // Skip steps with no actionable content (no quest actions, no waypoints, etc.)
                if (!HasActionableContent(step))
                    continue;

                var result = StepScorer.Score(step, state);
                if (result.Valid && result.Score > 0)
                {
                    candidates.Add(new CandidateStep
                    {
                        StepIndex = i,
                        Score = result.Score,
                        Reason = result.Reason
                    });
                }
            }

            if (candidates.Count == 0)
            {
                return new GuideResumePoint
                {
                    StartIndex = 0,
                    MarkerIndex = -1,
                    Reason = "No scored match found, starting from beginning."
                };
            }

            // Sort by score descending, then by step index ascending (prefer earlier for ties)
            candidates.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.StepIndex.CompareTo(b.StepIndex);
            });

            var best = candidates[0];

            if (best.Score < ConfidenceThreshold)
            {
                // Low confidence — find earliest valid candidate as conservative fallback
                var earliest = best;
                for (var i = 1; i < candidates.Count; i++)
                {
                    if (candidates[i].StepIndex < earliest.StepIndex)
                        earliest = candidates[i];
                }

                return new GuideResumePoint
                {
                    StartIndex = earliest.StepIndex,
                    MarkerIndex = earliest.StepIndex,
                    Reason = $"Low confidence (best score {best.Score} < {ConfidenceThreshold}). " +
                             $"Conservative fallback to step {earliest.StepIndex + 1}."
                };
            }

            return new GuideResumePoint
            {
                StartIndex = best.StepIndex,
                MarkerIndex = best.StepIndex,
                Reason = $"Score-based match: step {best.StepIndex + 1} with score {best.Score}."
            };
        }

        static bool HasActionableContent(GuideStep step)
        {
            return step.QuestActions.Count > 0 ||
                   step.CollectItems.Count > 0 ||
                   step.XpTarget != null ||
                   step.Waypoints.Count > 0 ||
                   !string.IsNullOrEmpty(step.TargetNpcName) ||
                   step.UseItemId > 0 ||
                   step.UseHearthstone ||
                   step.IsVendor ||
                   step.IsSetHome ||
                   !string.IsNullOrEmpty(step.FlyDestination) ||
                   step.MobNames.Count > 0;
        }
    }
}
