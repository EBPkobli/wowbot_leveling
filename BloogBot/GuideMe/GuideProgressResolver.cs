using BloogBot.Game;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BloogBot.GuideMe
{
    public class GuideResumePoint
    {
        public int StartIndex { get; set; }
        public int MarkerIndex { get; set; } = -1;
        public bool AppearsComplete { get; set; }
        public string Reason { get; set; }
    }

    public static class GuideProgressResolver
    {
        enum StepProgressState
        {
            Neutral,
            Passed,
            NeedsExecution,
            Blocked
        }

        sealed class StepProgressEvaluation
        {
            public StepProgressState State { get; set; }
            public bool HasAnchor { get; set; }
            public string Reason { get; set; }
            public List<GuideQuestAction> PassedQuestActions { get; } = new List<GuideQuestAction>();
        }

        /// <summary>
        /// Refactored ResolverContext that uses QuestRuntimeState (batch Lua)
        /// instead of hundreds of individual LuaCallWithResult calls.
        /// </summary>
        sealed class ResolverContext
        {
            readonly Dictionary<string, bool> itemCountCache = new Dictionary<string, bool>(StringComparer.Ordinal);
            readonly HashSet<int> expectedQuestLog = new HashSet<int>();
            readonly HashSet<int> expectedTurnIns = new HashSet<int>();
            readonly HashSet<int> removedFromExpectedQuestLog = new HashSet<int>();
            readonly Dictionary<int, int> futureTurnInSteps = new Dictionary<int, int>();

            QuestRuntimeState runtimeState;

            public GuideResumePoint DetermineResumePoint(IReadOnlyList<GuideStep> steps)
            {
                if (Functions.GetPlayerGuid() <= 0)
                {
                    return new GuideResumePoint
                    {
                        StartIndex = 0,
                        Reason = "Player state unavailable, starting from the beginning."
                    };
                }

                // Single batch capture replaces hundreds of individual Lua calls
                runtimeState = QuestStateReader.CaptureState();
                BuildFutureTurnInMap(steps);

                var evaluations = new StepProgressEvaluation[steps.Count];
                var firstActiveAnchorIndex = -1;

                for (var i = 0; i < steps.Count; i++)
                {
                    var evaluation = EvaluateStep(steps[i], i);
                    evaluations[i] = evaluation;
                    ApplyStepToExpectedQuestLog(steps[i], evaluation);

                    if (firstActiveAnchorIndex < 0 &&
                        evaluation.HasAnchor &&
                        evaluation.State == StepProgressState.NeedsExecution)
                    {
                        firstActiveAnchorIndex = i;
                    }
                }

                if (firstActiveAnchorIndex >= 0)
                {
                    var startIndex = FindResumeStartIndex(evaluations, firstActiveAnchorIndex);
                    return new GuideResumePoint
                    {
                        StartIndex = startIndex,
                        MarkerIndex = firstActiveAnchorIndex,
                        Reason = $"{evaluations[firstActiveAnchorIndex].Reason} Resuming at step {startIndex + 1} for active marker step {firstActiveAnchorIndex + 1}."
                    };
                }

                var lastPassedAnchorIndex = -1;
                for (var i = 0; i < steps.Count; i++)
                {
                    var evaluation = evaluations[i];
                    if (evaluation != null &&
                        evaluation.HasAnchor &&
                        evaluation.State == StepProgressState.Passed)
                    {
                        lastPassedAnchorIndex = i;
                    }
                }

                if (lastPassedAnchorIndex >= 0)
                {
                    var fallbackIndexAfterProgress = Math.Min(lastPassedAnchorIndex + 1, steps.Count);
                    return new GuideResumePoint
                    {
                        StartIndex = fallbackIndexAfterProgress,
                        MarkerIndex = lastPassedAnchorIndex,
                        AppearsComplete = fallbackIndexAfterProgress >= steps.Count,
                        Reason = $"All actionable markers up to step {lastPassedAnchorIndex + 1} appear satisfied."
                    };
                }

                return new GuideResumePoint
                {
                    StartIndex = 0,
                    MarkerIndex = -1,
                    AppearsComplete = false,
                    Reason = "No quest marker found, starting from the beginning."
                };
            }

            void BuildFutureTurnInMap(IReadOnlyList<GuideStep> steps)
            {
                futureTurnInSteps.Clear();
                if (steps == null)
                    return;

                for (var i = 0; i < steps.Count; i++)
                {
                    var step = steps[i];
                    if (step?.QuestActions == null)
                        continue;

                    foreach (var qa in step.QuestActions)
                    {
                        if (qa == null || qa.Action != "turnin" || qa.QuestId <= 0)
                            continue;

                        if (!futureTurnInSteps.ContainsKey(qa.QuestId))
                            futureTurnInSteps[qa.QuestId] = i;
                    }
                }
            }

            static int FindResumeStartIndex(IReadOnlyList<StepProgressEvaluation> evaluations, int activeIndex)
            {
                var previousAnchorIndex = -1;
                for (var i = activeIndex - 1; i >= 0; i--)
                {
                    var evaluation = evaluations[i];
                    if (evaluation != null && evaluation.HasAnchor)
                    {
                        previousAnchorIndex = i;
                        break;
                    }
                }

                return Math.Max(0, previousAnchorIndex + 1);
            }

            StepProgressEvaluation EvaluateStep(GuideStep step, int stepIndex)
            {
                if (step == null)
                    return new StepProgressEvaluation { State = StepProgressState.Neutral };

                if (step.RequiredLevel > 0 && runtimeState.Player.Level < step.RequiredLevel)
                {
                    return new StepProgressEvaluation
                    {
                        HasAnchor = true,
                        State = StepProgressState.NeedsExecution,
                        Reason = $"Level gate at step {step.StepIndex + 1}: need {step.RequiredLevel}, current {runtimeState.Player.Level}."
                    };
                }

                var hasAnchor = HasExecutionAnchor(step);

                if (step.IsQuestAvailableIds.Count > 0)
                {
                    if (!step.IsQuestAvailableIds.Any(IsQuestAvailableOrExpected))
                        return PassedStep("Quest availability condition hides this step.", hasAnchor);
                }

                if (step.IsOnQuestIds.Count > 0)
                {
                    if (!step.IsOnQuestIds.Any(IsQuestInLogOrExpected))
                        return PassedStep("Quest-in-log condition hides this step.", hasAnchor);
                }

                if (step.IsQuestTurnedInIds.Count > 0)
                {
                    if (!step.IsQuestTurnedInIds.Any(IsQuestCompletedOrExpected))
                        return PassedStep("Quest-turned-in condition hides this step.", hasAnchor);
                }

                if (step.IsQuestComplete)
                {
                    var questCompleteVisible = IsQuestInLogOrExpected(step.IsQuestCompleteId) &&
                                               AreAllQuestObjectivesComplete(step.IsQuestCompleteId);
                    if (!questCompleteVisible)
                        return PassedStep($"Quest {step.IsQuestCompleteId} is not complete yet, hiding step.", hasAnchor);
                }

                foreach (var moneyRequirement in step.MoneyRequirements)
                {
                    if (!IsMoneyRequirementSatisfied(moneyRequirement))
                        return PassedStep("Money condition hides this step.", hasAnchor);
                }

                foreach (var itemCountRequirement in step.ItemCountRequirements)
                {
                    if (!IsItemCountRequirementSatisfied(itemCountRequirement))
                        return PassedStep("Item count condition hides this step.", hasAnchor);
                }

                var evaluation = new StepProgressEvaluation
                {
                    HasAnchor = hasAnchor
                };
                var hasExecutableElement = false;
                var hasBlockedElement = false;

                foreach (var qa in step.QuestActions)
                {
                    evaluation.HasAnchor = true;
                    hasExecutableElement = true;

                    if (qa.Action == "accept")
                    {
                        if (IsQuestInLogOrExpected(qa.QuestId) || IsQuestCompletedOrExpected(qa.QuestId))
                        {
                            evaluation.PassedQuestActions.Add(qa);
                            continue;
                        }

                        return NeedsExecution($"Quest {qa.QuestId} is not accepted yet.");
                    }

                    if (qa.Action == "turnin")
                    {
                        if (IsQuestCompletedOrExpected(qa.QuestId))
                        {
                            evaluation.PassedQuestActions.Add(qa);
                            continue;
                        }

                        if (qa.RequiredTurnInQuestId > 0 &&
                            !IsQuestCompletedOrExpected(qa.RequiredTurnInQuestId))
                        {
                            hasBlockedElement = true;
                            continue;
                        }

                        if (IsQuestInLogOrExpected(qa.QuestId))
                        {
                            if (AreAllQuestObjectivesComplete(qa.QuestId))
                                return NeedsExecution($"Quest {qa.QuestId} is ready to turn in.");

                            if (qa.SkipIfIncomplete || HasFutureTurnInAfter(qa.QuestId, stepIndex))
                            {
                                hasBlockedElement = true;
                                continue;
                            }

                            hasBlockedElement = true;
                            continue;
                        }

                        if (qa.SkipIfMissing || HasFutureTurnInAfter(qa.QuestId, stepIndex))
                        {
                            evaluation.PassedQuestActions.Add(qa);
                            continue;
                        }

                        hasBlockedElement = true;
                        continue;
                    }

                    if (qa.Action == "complete")
                    {
                        var isComplete = qa.ObjectiveIndex > 0
                            ? IsQuestObjectiveComplete(qa.QuestId, qa.ObjectiveIndex)
                            : AreAllQuestObjectivesComplete(qa.QuestId);

                        if (isComplete || IsQuestCompletedOrExpected(qa.QuestId))
                        {
                            evaluation.PassedQuestActions.Add(qa);
                            continue;
                        }

                        if (IsQuestInLogOrExpected(qa.QuestId))
                        {
                            return NeedsExecution(
                                qa.ObjectiveIndex > 0
                                    ? $"Quest {qa.QuestId} objective {qa.ObjectiveIndex} is not complete."
                                    : $"Quest {qa.QuestId} objectives are not complete.");
                        }

                        if (qa.SkipIfMissing || HasFutureTurnInAfter(qa.QuestId, stepIndex))
                        {
                            evaluation.PassedQuestActions.Add(qa);
                            continue;
                        }

                        hasBlockedElement = true;
                        continue;
                    }
                }

                foreach (var waypoint in step.Waypoints)
                {
                    if (waypoint.QuestId <= 0 || waypoint.ObjectiveIndex <= 0)
                        continue;

                    evaluation.HasAnchor = true;
                    hasExecutableElement = true;

                    if (IsQuestCompletedOrExpected(waypoint.QuestId) ||
                        IsQuestObjectiveComplete(waypoint.QuestId, waypoint.ObjectiveIndex))
                    {
                        continue;
                    }

                    if (IsQuestInLogOrExpected(waypoint.QuestId))
                    {
                        return NeedsExecution(
                            $"Quest waypoint for {waypoint.QuestId} objective {waypoint.ObjectiveIndex} is still relevant.");
                    }

                    hasBlockedElement = true;
                }

                foreach (var collectItem in step.CollectItems)
                {
                    evaluation.HasAnchor = true;
                    hasExecutableElement = true;

                    var satisfiesQuestObjective = collectItem.QuestId > 0 &&
                                                  collectItem.ObjectiveIndex > 0 &&
                                                  IsQuestObjectiveComplete(collectItem.QuestId, collectItem.ObjectiveIndex);
                    var satisfiesQuestCompletion = collectItem.QuestId > 0 &&
                                                   IsQuestCompletedOrExpected(collectItem.QuestId);
                    var satisfiesInventory = HasItemCount(collectItem.ItemId, collectItem.Quantity);

                    if (satisfiesQuestObjective || satisfiesQuestCompletion || satisfiesInventory)
                        continue;

                    if (collectItem.QuestId > 0 &&
                        !IsQuestInLogOrExpected(collectItem.QuestId) &&
                        !IsQuestCompletedOrExpected(collectItem.QuestId))
                    {
                        hasBlockedElement = true;
                        continue;
                    }

                    return NeedsExecution($"Need {collectItem.Quantity}x item {collectItem.ItemId}.");
                }

                if (step.XpTarget != null)
                {
                    evaluation.HasAnchor = true;
                    hasExecutableElement = true;
                    if (!hasBlockedElement && !IsXpTargetReached(step.XpTarget))
                        return NeedsExecution("XP target for this step is not reached yet.");
                }

                if (!hasExecutableElement && evaluation.HasAnchor)
                {
                    return NeedsExecution("Travel or interaction step is still relevant.");
                }

                evaluation.State = evaluation.HasAnchor
                    ? (hasBlockedElement ? StepProgressState.Blocked : StepProgressState.Passed)
                    : StepProgressState.Neutral;
                return evaluation;
            }

            void ApplyStepToExpectedQuestLog(GuideStep step, StepProgressEvaluation evaluation)
            {
                if (step == null || evaluation == null)
                    return;

                foreach (var qa in evaluation.PassedQuestActions)
                {
                    if (qa.Action == "accept")
                    {
                        expectedQuestLog.Add(qa.QuestId);
                        removedFromExpectedQuestLog.Remove(qa.QuestId);
                        expectedTurnIns.Remove(qa.QuestId);
                    }
                    else if (qa.Action == "turnin")
                    {
                        expectedQuestLog.Remove(qa.QuestId);
                        removedFromExpectedQuestLog.Add(qa.QuestId);
                        expectedTurnIns.Add(qa.QuestId);
                    }
                }
            }

            static StepProgressEvaluation NeedsExecution(string reason)
            {
                return new StepProgressEvaluation
                {
                    HasAnchor = true,
                    State = StepProgressState.NeedsExecution,
                    Reason = reason
                };
            }

            static StepProgressEvaluation PassedStep(string reason, bool hasAnchor)
            {
                return new StepProgressEvaluation
                {
                    HasAnchor = hasAnchor,
                    State = hasAnchor ? StepProgressState.Passed : StepProgressState.Neutral,
                    Reason = reason
                };
            }

            static bool HasExecutionAnchor(GuideStep step)
            {
                if (step == null)
                    return false;

                return step.QuestActions.Count > 0 ||
                       step.CollectItems.Count > 0 ||
                       step.XpTarget != null ||
                       step.Waypoints.Count > 0 ||
                       !string.IsNullOrEmpty(step.TargetNpcName) ||
                       !string.IsNullOrEmpty(step.Description) ||
                       step.UseItemId > 0 ||
                       step.UseHearthstone ||
                       step.IsVendor ||
                       step.IsSetHome ||
                       !string.IsNullOrEmpty(step.FlyDestination) ||
                       !string.IsNullOrEmpty(step.TrainAction) ||
                       step.MobNames.Count > 0;
            }

            // --- All query methods now use runtimeState (batch-captured) instead of individual Lua calls ---

            bool IsXpTargetReached(GuideXpTarget target)
            {
                var level = runtimeState.Player.Level;
                var xp = runtimeState.Player.Xp;
                var xpMax = runtimeState.Player.XpMax;

                if (target.IsBelow)
                    return level < target.Level;

                if (target.XpOffset > 0)
                    return level > target.Level || (level == target.Level && xp >= target.XpOffset);

                if (target.XpFromLevel > 0)
                    return level >= target.Level || (level == target.Level - 1 && (xpMax - xp) <= target.XpFromLevel);

                return level >= target.Level;
            }

            bool IsQuestInLogOrExpected(int questId) =>
                ((runtimeState.IsQuestInLog(questId) && !removedFromExpectedQuestLog.Contains(questId)) ||
                 expectedQuestLog.Contains(questId));

            bool IsQuestCompletedOrExpected(int questId) =>
                runtimeState.IsQuestCompleted(questId) || expectedTurnIns.Contains(questId);

            bool IsQuestAvailableOrExpected(int questId)
            {
                return !IsQuestInLogOrExpected(questId) &&
                       !IsQuestCompletedOrExpected(questId);
            }

            bool HasFutureTurnInAfter(int questId, int currentStepIndex)
            {
                return futureTurnInSteps.TryGetValue(questId, out var futureStepIndex) &&
                       futureStepIndex > currentStepIndex;
            }

            bool IsQuestObjectiveComplete(int questId, int objectiveIndex) =>
                runtimeState.IsObjectiveComplete(questId, objectiveIndex);

            bool AreAllQuestObjectivesComplete(int questId) =>
                runtimeState.AreAllObjectivesComplete(questId);

            bool HasItemCount(int itemId, int count)
            {
                var key = $"{itemId}:{count}";
                bool value;
                if (itemCountCache.TryGetValue(key, out value))
                    return value;

                // Item counts are not part of the batch snapshot (too many item IDs).
                // Use a single Lua call per unique item check (still cached per resolve session).
                value = QuestStateReader.GetItemCount(itemId) >= count;
                itemCountCache[key] = value;
                return value;
            }

            bool IsItemCountRequirementSatisfied(GuideItemCountRequirement requirement)
            {
                if (requirement == null || requirement.ItemIds.Count == 0)
                    return true;

                var count = 0;
                foreach (var itemId in requirement.ItemIds)
                {
                    count += QuestStateReader.GetItemCount(itemId, requirement.IncludeBank);
                }

                if (requirement.IsEqual)
                    return count == requirement.Quantity;

                if (requirement.Operator < 0)
                    return count < requirement.Quantity;

                if (requirement.Operator > 0)
                    return count > requirement.Quantity;

                return count >= requirement.Quantity;
            }

            bool IsMoneyRequirementSatisfied(GuideMoneyRequirement requirement)
            {
                var currentMoney = runtimeState.Player.Money;
                return requirement.IsGreaterThan
                    ? currentMoney >= requirement.CopperAmount
                    : currentMoney < requirement.CopperAmount;
            }
        }

        public static GuideResumePoint DetermineResumePoint(IReadOnlyList<GuideStep> steps)
        {
            if (steps == null || steps.Count == 0)
            {
                return new GuideResumePoint
                {
                    StartIndex = 0,
                    Reason = "Guide is empty."
                };
            }

            try
            {
                return ThreadSynchronizer.RunOnMainThread(() =>
                {
                    // Ensure MatchConditions are built for score-based matching
                    StepMatchConditionsBuilder.BuildAll((IList<GuideStep>)steps);

                    // Run both resolvers and pick the better result
                    var context = new ResolverContext();
                    var anchorResult = context.DetermineResumePoint(steps);

                    // Score-based resolver uses the same runtime state
                    var runtimeState = QuestStateReader.CaptureState();
                    var scoreResult = ScoreBasedResumeResolver.Resolve(steps, runtimeState);

                    // If score-based found a later valid step, prefer it (more accurate).
                    // If anchor-based found something and score-based didn't, keep anchor.
                    // If both found step 0, use anchor's reason (it checked more conditions).
                    if (scoreResult.StartIndex > anchorResult.StartIndex && scoreResult.StartIndex > 0)
                    {
                        Logger.Log($"[Resume] Score-based resume chose step {scoreResult.StartIndex + 1} (score method). " +
                                   $"Anchor-based would have chosen step {anchorResult.StartIndex + 1}.");
                        return scoreResult;
                    }

                    if (anchorResult.StartIndex > 0)
                    {
                        Logger.Log($"[Resume] Anchor-based resume chose step {anchorResult.StartIndex + 1}. " +
                                   $"Score-based would have chosen step {scoreResult.StartIndex + 1}.");
                        return anchorResult;
                    }

                    // Both at 0 or score is behind — go with anchor
                    return anchorResult;
                });
            }
            catch (Exception e)
            {
                Logger.Log(e);
                return new GuideResumePoint
                {
                    StartIndex = 0,
                    Reason = $"Resume analysis failed: {e.Message}"
                };
            }
        }
    }
}
