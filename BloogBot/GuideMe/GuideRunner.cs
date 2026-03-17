using BloogBot.AI;
using BloogBot.Game;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Standalone async executor for guide steps.
    /// Runs its own update loop independently from the main Bot state machine.
    /// Supports running a full guide (list of steps) sequentially.
    /// Handles smart skipping: quest state, #completewith, #sticky, #optional, #requires.
    /// </summary>
    public class GuideRunner
    {
        readonly Stack<IBotState> states = new Stack<IBotState>();
        readonly Action<string> log;
        readonly Func<bool> shouldAutoVendorWhenFull;
        volatile bool running;

        List<GuideStep> guideSteps;
        int currentStepIndex;
        readonly HashSet<string> completedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool Running => running;
        public int CurrentStepIndex => currentStepIndex;
        public int TotalSteps => guideSteps?.Count ?? 0;
        public event Action<bool> RunningChanged;

        public GuideRunner(Action<string> log, Func<bool> shouldAutoVendorWhenFull = null)
        {
            this.shouldAutoVendorWhenFull = shouldAutoVendorWhenFull;
            // Wrap log to always dispatch to WPF UI thread
            this.log = msg =>
            {
                var app = Application.Current;
                if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
                    app.Dispatcher.BeginInvoke(new Action(() => log(msg)));
                else
                    log(msg);
            };
        }

        /// <summary>
        /// Start a single step (legacy/backward compatible).
        /// </summary>
        public void Start(GuideStep step)
        {
            StartSteps(new List<GuideStep> { step });
        }

        /// <summary>
        /// Start executing a list of guide steps sequentially.
        /// </summary>
        public void StartSteps(List<GuideStep> steps, int startIndex = 0)
        {
            if (running)
            {
                log("[GuideMe] Already running, stop first.");
                return;
            }

            guideSteps = steps;
            currentStepIndex = startIndex;
            completedLabels.Clear();
            SetRunning(true);

            log($"[GuideMe] Starting guide with {steps.Count} steps (from step {startIndex})");
            ThreadSynchronizer.RunOnMainThread(() => PushCurrentStep());
            RunLoop();
        }

        public void Stop()
        {
            SetRunning(false);
            try
            {
                ThreadSynchronizer.RunOnMainThread(() =>
                {
                    while (states.Count > 0)
                        states.Pop();
                    var player = ObjectManager.Player;
                    if (player != null)
                        player.StopAllMovement();
                });
            }
            catch { }
            log("[GuideMe] Stopped.");
        }

        /// <summary>
        /// Skip to the next step.
        /// </summary>
        public void SkipStep()
        {
            if (!running) return;
            while (states.Count > 0)
                states.Pop();
            currentStepIndex++;
            log($"[GuideMe] Skipped to step {currentStepIndex}");
        }

        void PushCurrentStep()
        {
            states.Clear();

            while (guideSteps != null && currentStepIndex < guideSteps.Count)
            {
                var step = guideSteps[currentStepIndex];

                // Track completed labels
                if (!string.IsNullOrEmpty(step.Label))
                    completedLabels.Add(step.Label);

                // --- Skip logic ---

                // Skip #completewith steps with no navigable content
                if (step.CompletewithNext && step.Waypoints.Count == 0 && step.QuestActions.Count == 0
                    && string.IsNullOrEmpty(step.TargetNpcName) && !step.HasGrindObjective)
                {
                    log($"[GuideMe] Skip: completewith step {currentStepIndex} ({step.Description})");
                    currentStepIndex++;
                    continue;
                }

                // Skip #requires steps if required label hasn't been completed
                if (!string.IsNullOrEmpty(step.RequiresLabel) && !completedLabels.Contains(step.RequiresLabel))
                {
                    log($"[GuideMe] Skip: requires '{step.RequiresLabel}' not met (step {currentStepIndex})");
                    currentStepIndex++;
                    continue;
                }

                // Skip #sticky steps with no actionable content
                if (step.IsSticky && step.QuestActions.Count == 0 && step.Waypoints.Count == 0
                    && string.IsNullOrEmpty(step.TargetNpcName) && !step.HasGrindObjective)
                {
                    log($"[GuideMe] Skip: sticky step {currentStepIndex} with no actions");
                    currentStepIndex++;
                    continue;
                }

                // Skip empty steps (no waypoints, no quests, no NPC, no special action, no grind)
                if (step.Waypoints.Count == 0 && step.QuestActions.Count == 0
                    && string.IsNullOrEmpty(step.TargetNpcName)
                    && string.IsNullOrEmpty(step.FlyDestination)
                    && !step.IsSetHome
                    && !step.IsVendor
                    && !step.HasGrindObjective
                    && !step.UseHearthstone
                    && step.RequiredLevel <= 0
                    && string.IsNullOrEmpty(step.TrainAction))
                {
                    log($"[GuideMe] Skip: empty step {currentStepIndex}");
                    currentStepIndex++;
                    continue;
                }

                // Create the state — it will do its own quest pre-check
                var state = new GuideMeState(states, step, log, shouldAutoVendorWhenFull);

                // If GuideMeState decided to skip at construction (all quests done, .fly, .train)
                if (state.SkippedAtStart)
                {
                    currentStepIndex++;
                    continue;
                }

                states.Push(state);
                return;
            }

            // No more steps
        }

        async void RunLoop()
        {
            while (running)
            {
                try
                {
                    ThreadSynchronizer.RunOnMainThread(() =>
                    {
                        if (!running) return;

                        if (states.Count == 0)
                        {
                            // Current step finished, advance to next
                            currentStepIndex++;
                            if (guideSteps != null && currentStepIndex < guideSteps.Count)
                            {
                                PushCurrentStep();
                            }
                            else
                            {
                                SetRunning(false);
                                return;
                            }
                        }

                        if (!running) return;

                        var player = ObjectManager.Player;
                        if (player != null)
                            player.AntiAfk();

                        if (states.Count > 0)
                            states.Peek()?.Update();
                    });

                    await Task.Delay(100);
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                    log($"[GuideMe] Error: {e.Message}");
                }
            }

            SetRunning(false);
            log("[GuideMe] Guide finished.");
        }

        void SetRunning(bool value)
        {
            if (running == value)
                return;

            running = value;
            RunningChanged?.Invoke(value);
        }
    }
}
