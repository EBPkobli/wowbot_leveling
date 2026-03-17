using BloogBot.AI;
using BloogBot.Game;
using BloogBot.Game.Enums;
using BloogBot.Game.Objects;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// State machine that executes a single GuideStep:
    /// 1. Pre-check quest state (skip if already done)
    /// 2. Navigate through waypoints (multiple .goto per step)
    /// 3. Find and target the NPC
    /// 4. Interact with NPC
    /// 5. Accept/turnin quests via Lua (with quest state awareness)
    /// 6. Handle special actions: .fly, .home, .train
    /// 7. Grind quest objectives: kill mobs, collect items, grind XP
    /// </summary>
    public class GuideMeState : IBotState
    {
        enum Phase
        {
            Navigating,
            FindingNpc,
            MovingToNpc,
            Interacting,
            WaitingForDialog,
            ProcessingQuests,
            SellingItems,
            SettingHome,
            UsingHearthstone,   // Cast hearthstone and wait for channel
            UsingQuestItem,     // Use a non-hearthstone quest item and verify progress
            GrindingForLevel,   // Grind mobs until level requirement met
            // Grinding phases for quest objectives
            GrindingObjective,  // Check progress, find next target
            MovingToGrindMob,   // Navigate to target mob
            TravelingToVendor,  // Temporary vendor trip while guide grinding
            FindingVendor,
            ReturningFromVendor,
            Fighting,           // In combat with target
            LootingMob,         // Looting kill
            Done
        }

        readonly Stack<IBotState> botStates;
        readonly GuideStep step;
        readonly uint mapId;
        readonly LocalPlayer player;
        readonly Action<string> log;
        readonly Func<bool> shouldAutoVendorWhenInventoryFull;
        static readonly Dictionary<string, ZoneCalibrationState> zoneCalibrationStates =
            new Dictionary<string, ZoneCalibrationState>(StringComparer.OrdinalIgnoreCase);

        // Waypoint navigation
        List<Position> worldWaypoints;
        int currentWaypointIndex;
        List<float> waypointDistances;

        Phase phase = Phase.Navigating;
        WoWUnit targetNpc;
        ulong targetNpcGuid;
        int interactAttempts;
        int waitTicks;
        int stuckCount;
        Position lastPosition;
        int questActionIndex;
        int questSubPhase; // 0=precheck+gossip, 1=waitPanel, 2=waitReward, 3=verify
        bool questActionsPreFiltered;
        string skippedQuestActionSummary;
        List<WoWItem> itemsToSell;
        int sellItemIndex;

        // Grinding state
        WoWUnit grindTarget;        // Current mob we're fighting/moving to
        int grindSearchTicks;       // Ticks spent searching for a mob
        int fightTicks;             // Ticks in combat
        int lootTicks;              // Ticks spent looting
        int grindWaypointIndex;     // Cycle through waypoints while grinding
        int objectiveCheckCooldown; // Rate-limit Lua calls for progress
        string lastObjectiveProgressLog;
        Phase grindReturnPhase;     // Where to return after combat/loot (GrindingObjective or GrindingForLevel)

        // Cached quest runtime state — refreshed every N ticks via QuestStateReader
        QuestRuntimeState cachedQuestState;
        int questStateCacheTick;
        bool objectiveCompletionHandled;
        bool vendorErrandActive;
        Npc vendorErrandNpc;
        Position vendorErrandReturnPosition;
        Phase vendorErrandResumePhase = Phase.GrindingObjective;
        int vendorSearchTicks;
        bool vendorUnavailableLogged;
        bool vendorNoSellablesLogged;
        int pathFailureCount;
        int directFallbackCount;
        float? lastMovementDistance;
        float? bestMovementDistance;
        int stagnantMovementTicks;
        int noProgressTicks;
        string lastMovementTargetKey;
        SmartMoveMode lastSmartMoveMode;
        string lastSmartMoveSummary;
        GuideLuaSnapshot lastLuaSnapshot;
        int luaSnapshotTick;
        bool lastQuestDialogMatched;
        bool lastQuestDialogHadEntries;
        int interactiveUseAttempts;
        int interactiveUseBaselineItemCount = -1;
        string lastInteractiveProgressSnapshot;

        const float DEFAULT_REACH_DISTANCE = 5f;
        const float NPC_INTERACT_DISTANCE = 4f;
        const float NPC_SEARCH_DISTANCE = 80f;
        const float MOB_SEARCH_DISTANCE = 60f;
        const float MELEE_RANGE = 5f;
        const float LOOT_RANGE = 5f;
        const int MAX_INTERACT_ATTEMPTS = 5;
        const int NPC_FIND_TIMEOUT = 80; // ~8 seconds
        const int GRIND_SEARCH_TIMEOUT = 150; // ~15 seconds before wandering

        /// <summary>
        /// True if this step was determined to be already complete at construction time.
        /// The runner checks this to auto-advance.
        /// </summary>
        public bool SkippedAtStart { get; private set; }

        public GuideMeState(Stack<IBotState> botStates, GuideStep step, Action<string> log, Func<bool> shouldAutoVendorWhenInventoryFull)
        {
            this.botStates = botStates;
            this.step = step;
            this.log = log;
            this.shouldAutoVendorWhenInventoryFull = shouldAutoVendorWhenInventoryFull;
            player = ObjectManager.Player;

            var firstZone = step.Zone ?? "Durotar";
            mapId = CoordinateConverter.GetMapId(firstZone) ?? ObjectManager.MapId;

            // --- Pre-check: skip step if all quest actions are already satisfied ---
            if (step.QuestActions.Count > 0)
            {
                PreFilterQuestActions();
                if (step.QuestActions.Count == 0)
                {
                    var reason = string.IsNullOrEmpty(skippedQuestActionSummary)
                        ? "quest actions already satisfied"
                        : skippedQuestActionSummary;
                    log($"[GuideMe] Step {step.StepIndex}: skipping quest actions because {reason}");
                    SkippedAtStart = true;
                    phase = Phase.Done;
                    return;
                }
            }

            // --- .hs / .use 6948: Use Hearthstone ---
            if (step.UseHearthstone)
            {
                // Check if HS is on cooldown
                if (IsHearthstoneOnCooldown())
                {
                    log($"[GuideMe] Step {step.StepIndex}: Hearthstone on cooldown — skipping (will walk)");
                    SkippedAtStart = true;
                    phase = Phase.Done;
                    return;
                }
                log($"[GuideMe] Step {step.StepIndex}: Using Hearthstone...");
                phase = Phase.UsingHearthstone;
                waitTicks = 0;
                return;
            }

            // --- Pre-check: .fly action — log and skip (taxi not automated) ---
            if (!string.IsNullOrEmpty(step.FlyDestination))
            {
                log($"[GuideMe] Step {step.StepIndex}: .fly {step.FlyDestination} — SKIP (taxi not supported, fly manually)");
                SkippedAtStart = true;
                phase = Phase.Done;
                return;
            }

            // --- Pre-check: .train action — log and skip ---
            if (!string.IsNullOrEmpty(step.TrainAction))
            {
                log($"[GuideMe] Step {step.StepIndex}: .train {step.TrainAction} — SKIP (train manually)");
                SkippedAtStart = true;
                phase = Phase.Done;
                return;
            }

            BuildWorldWaypoints();
            currentWaypointIndex = 0;

            log($"[GuideMe] Step {step.StepIndex}: {step}");
            if (step.HasGrindObjective)
                log($"[GuideMe] Grind objective — mobs: [{string.Join(", ", step.MobNames)}]");
            if (worldWaypoints.Count > 0)
                log($"[GuideMe] {worldWaypoints.Count} waypoint(s), first={worldWaypoints[0]}");
            else if (!string.IsNullOrEmpty(step.TargetNpcName))
                log($"[GuideMe] No waypoints, looking for NPC: {step.TargetNpcName}");

            // --- Pre-check: if grind objective is already satisfied, skip ---
            if (step.HasGrindObjective && IsGrindObjectiveComplete())
            {
                log($"[GuideMe] Step {step.StepIndex}: Grind objective already complete, skipping");
                SkippedAtStart = true;
                phase = Phase.Done;
                return;
            }

            // --- Pre-check: #level requirement — grind if too low ---
            if (step.RequiredLevel > 0 && GetPlayerLevel() < step.RequiredLevel)
            {
                log($"[GuideMe] Step {step.StepIndex}: Requires level {step.RequiredLevel}, player is {GetPlayerLevel()} — grinding to level up");
                phase = Phase.GrindingForLevel;
                return;
            }

            // For NPC-driven steps, trust nearby live NPC data before raw guide coordinates.
            if (ShouldPreferNpcSearchFirst())
            {
                log($"[GuideMe] Step {step.StepIndex}: preferring NPC search before waypoint navigation for '{step.TargetNpcName}'");
                phase = Phase.FindingNpc;
            }
            // If no waypoints, jump to NPC finding or quest phase or home phase or grinding
            else if (worldWaypoints.Count == 0)
            {
                if (step.HasGrindObjective)
                    phase = Phase.GrindingObjective;
                else if (step.IsSetHome && !string.IsNullOrEmpty(step.TargetNpcName))
                    phase = Phase.FindingNpc;
                else if (!string.IsNullOrEmpty(step.TargetNpcName))
                    phase = Phase.FindingNpc;
                else if (step.QuestActions.Count > 0)
                    phase = Phase.ProcessingQuests;
                else if (step.IsSetHome)
                    phase = Phase.SettingHome;
                else
                    phase = Phase.Done;
            }
        }

        bool ShouldPreferNpcSearchFirst()
        {
            if (string.IsNullOrEmpty(step.TargetNpcName))
                return false;

            return step.QuestActions.Count > 0 || step.IsVendor || step.IsSetHome;
        }

        bool HasInteractiveUseItem()
        {
            return step.UseItemId > 0 && !step.UseHearthstone;
        }

        void BuildWorldWaypoints()
        {
            worldWaypoints = new List<Position>();
            waypointDistances = new List<float>();

            var estimatedZ = player.Position.Z;
            var calibrationState = GetOrCreateZoneCalibrationState(lastLuaSnapshot);

            foreach (var wp in step.Waypoints)
            {
                var pos = ResolveWaypointPosition(wp, estimatedZ, calibrationState);
                if (pos != null)
                {
                    worldWaypoints.Add(pos);
                    waypointDistances.Add(wp.Dist > 0 ? wp.Dist : DEFAULT_REACH_DISTANCE);
                }
            }
        }

        Position ResolveWaypointPosition(GuideWaypoint waypoint, float estimatedZ, ZoneCalibrationState calibrationState)
        {
            if (waypoint == null)
                return null;

            var raw = CoordinateConverter.MapPercentToWorld(waypoint.Zone, waypoint.MapX, waypoint.MapY, estimatedZ, null, null);
            if (raw == null)
                return null;

            if (calibrationState == null)
                return raw;

            if (IsWaypointRememberedAsBad(calibrationState, waypoint))
                return raw;

            var effectiveOffsetX = calibrationState.OffsetX;
            var effectiveOffsetY = calibrationState.OffsetY;
            if ((!effectiveOffsetX.HasValue || !effectiveOffsetY.HasValue) &&
                calibrationState.LastReliableOffsetX.HasValue &&
                calibrationState.LastReliableOffsetY.HasValue)
            {
                effectiveOffsetX = calibrationState.LastReliableOffsetX;
                effectiveOffsetY = calibrationState.LastReliableOffsetY;
            }

            if (!effectiveOffsetX.HasValue || !effectiveOffsetY.HasValue)
                return raw;

            var transformed = CoordinateConverter.MapPercentToWorld(
                waypoint.Zone,
                waypoint.MapX,
                waypoint.MapY,
                estimatedZ,
                effectiveOffsetX,
                effectiveOffsetY);

            if (transformed == null)
                return raw;

            switch (GetEffectiveConfidence(calibrationState))
            {
                case SmartMoveConfidence.High:
                    return transformed;
                case SmartMoveConfidence.Medium:
                    return player.Position.DistanceTo(transformed) <= 120f ? transformed : raw;
                default:
                    return raw;
            }
        }

        public void Update()
        {
            RefreshSmartMoveSnapshot();

            if (phase != Phase.TravelingToVendor &&
                phase != Phase.FindingVendor &&
                phase != Phase.ReturningFromVendor &&
                phase != Phase.SellingItems &&
                TryStartVendorErrand())
            {
                return;
            }

            if (HasInteractiveUseItem() && IsInteractiveUseComplete())
            {
                log($"[GuideMe] Step {step.StepIndex}: interactive use objective already complete, skipping");
                SkippedAtStart = true;
                phase = Phase.Done;
                return;
            }

            switch (phase)
            {
                case Phase.Navigating:
                    UpdateNavigating();
                    break;
                case Phase.FindingNpc:
                    UpdateFindingNpc();
                    break;
                case Phase.MovingToNpc:
                    UpdateMovingToNpc();
                    break;
                case Phase.Interacting:
                    UpdateInteracting();
                    break;
                case Phase.WaitingForDialog:
                    UpdateWaitingForDialog();
                    break;
                case Phase.ProcessingQuests:
                    UpdateProcessingQuests();
                    break;
                case Phase.SellingItems:
                    UpdateSellingItems();
                    break;
                case Phase.SettingHome:
                    UpdateSettingHome();
                    break;
                case Phase.UsingHearthstone:
                    UpdateUsingHearthstone();
                    break;
                case Phase.UsingQuestItem:
                    UpdateUsingQuestItem();
                    break;
                case Phase.GrindingForLevel:
                    UpdateGrindingForLevel();
                    break;
                case Phase.GrindingObjective:
                    UpdateGrindingObjective();
                    break;
                case Phase.MovingToGrindMob:
                    UpdateMovingToGrindMob();
                    break;
                case Phase.TravelingToVendor:
                    UpdateTravelingToVendor();
                    break;
                case Phase.FindingVendor:
                    UpdateFindingVendor();
                    break;
                case Phase.ReturningFromVendor:
                    UpdateReturningFromVendor();
                    break;
                case Phase.Fighting:
                    UpdateFighting();
                    break;
                case Phase.LootingMob:
                    UpdateLootingMob();
                    break;
                case Phase.Done:
                    player.StopAllMovement();
                    log("[GuideMe] Step completed!");
                    botStates.Pop();
                    break;
            }
        }

        void UpdateNavigating()
        {
            // While navigating, check if grind mob is nearby (start fighting early)
            if (step.HasGrindObjective && step.MobNames.Count > 0)
            {
                var nearbyMob = FindGrindMob();
                if (nearbyMob != null && player.Position.DistanceTo(nearbyMob.Position) < 30f)
                {
                    grindTarget = nearbyMob;
                    log($"[GuideMe] Found grind target {nearbyMob.Name} nearby while navigating");
                    phase = Phase.MovingToGrindMob;
                    return;
                }
            }

            if (currentWaypointIndex >= worldWaypoints.Count)
            {
                // All waypoints done
                player.StopAllMovement();
                if (step.HasGrindObjective)
                    phase = Phase.GrindingObjective;
                else if (!string.IsNullOrEmpty(step.TargetNpcName))
                {
                    interactAttempts = 0;
                    phase = Phase.Interacting;
                }
                else if (HasInteractiveUseItem())
                {
                    phase = Phase.UsingQuestItem;
                    waitTicks = 0;
                }
                else if (step.QuestActions.Count > 0)
                    phase = Phase.ProcessingQuests;
                else
                    phase = Phase.Done;
                return;
            }

            var target = worldWaypoints[currentWaypointIndex];
            var reachDist = waypointDistances[currentWaypointIndex];

            if (player.Position.DistanceTo(target) < reachDist)
            {
                currentWaypointIndex++;
                if (currentWaypointIndex < worldWaypoints.Count)
                    log($"[GuideMe] Waypoint {currentWaypointIndex}/{worldWaypoints.Count}");
                return;
            }

            CheckStuck();

            MoveTowardWithPathFallback(target, $"step {step.StepIndex} waypoint");
        }

        void UpdateFindingNpc()
        {
            LogSmartMoveDecision(
                new SmartMoveDecision
                {
                    Mode = SmartMoveMode.NpcSearch,
                    Confidence = GetEffectiveConfidence(GetOrCreateZoneCalibrationState(lastLuaSnapshot)),
                    Reason = "Searching live NPC before trusting guide coordinates.",
                    ChosenTarget = step.TargetNpcName
                },
                BuildMovementContext(null, step.TargetNpcName));

            targetNpc = FindNpcByName(step.TargetNpcName);

            if (targetNpc != null)
            {
                targetNpcGuid = targetNpc.Guid;
                TryCalibrateFromTargetNpc(targetNpc);
                log($"[GuideMe] Found {step.TargetNpcName}");

                if (IsInteractionStep() && TryAcquireLuaTargetByName(step.TargetNpcName))
                {
                    ApplyConfidenceReward(GetOrCreateZoneCalibrationState(lastLuaSnapshot), 1, "live NPC reacquired during NPC search");
                    player.StopAllMovement();
                    log($"[GuideMe] SmartMove: acquired nearby {step.TargetNpcName} via Lua targeting; interacting directly");
                    phase = Phase.Interacting;
                    interactAttempts = 0;
                    waitTicks = 0;
                    return;
                }

                phase = Phase.MovingToNpc;
            }
            else
            {
                waitTicks++;
                if (waitTicks == 1)
                    log($"[GuideMe] Searching for NPC '{step.TargetNpcName}' before using guide coordinates");

                if (waitTicks > NPC_FIND_TIMEOUT)
                {
                    if (worldWaypoints.Count > 0)
                    {
                        log($"[GuideMe] Could not find NPC '{step.TargetNpcName}' nearby, falling back to waypoint navigation");
                        phase = Phase.Navigating;
                    }
                    else if (step.QuestActions.Count > 0)
                    {
                        log($"[GuideMe] Could not find NPC '{step.TargetNpcName}', continuing to quest processing");
                        phase = Phase.ProcessingQuests;
                    }
                    else
                    {
                        log($"[GuideMe] Could not find NPC '{step.TargetNpcName}', skipping step");
                        phase = Phase.Done;
                    }
                }
            }
        }

        string GetStepKind()
        {
            if (vendorErrandActive || step.IsVendor)
                return "vendor";
            if (step.IsSetHome)
                return "home";
            if (step.QuestActions.Any(qa => qa.Action == "turnin"))
                return "turnin";
            if (step.QuestActions.Any(qa => qa.Action == "accept"))
                return "accept";
            if (step.HasGrindObjective)
                return "objective";
            if (!string.IsNullOrEmpty(step.TargetNpcName))
                return "npc";
            if (step.Waypoints.Count > 0)
                return "travel";
            return "misc";
        }

        bool IsInteractionStep()
        {
            return !string.IsNullOrEmpty(step.TargetNpcName) &&
                   (step.QuestActions.Count > 0 || step.IsVendor || step.IsSetHome);
        }

        GuideLuaSnapshot CaptureLuaSnapshot()
        {
            try
            {
                var result = Functions.LuaCallWithResult(@"
                    SetMapToCurrentZone()
                    local x, y = GetPlayerMapPosition('player')
                    {0} = GetRealZoneText() or ''
                    {1} = GetSubZoneText() or ''
                    {2} = tostring(GetCurrentMapAreaID() or 0)
                    {3} = x and string.format('%.4f', x) or '0'
                    {4} = y and string.format('%.4f', y) or '0'
                    {5} = UnitExists('target') and '1' or '0'
                    {6} = UnitName('target') or ''
                    {7} = UnitIsDead('target') and '1' or '0'
                    {8} = UnitExists('target') and UnitCanAttack('player', 'target') and '0' or '1'
                    {9} = MerchantFrame and MerchantFrame:IsShown() and '1' or '0'
                    {10} = GossipFrame and GossipFrame:IsShown() and '1' or '0'
                ");

                var snapshot = new GuideLuaSnapshot();
                if (result.Length >= 11)
                {
                    snapshot.ZoneText = result[0];
                    snapshot.SubZoneText = result[1];
                    int.TryParse(result[2], out var mapAreaId);
                    snapshot.MapAreaId = mapAreaId;
                    float.TryParse(result[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mapX);
                    float.TryParse(result[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mapY);
                    snapshot.PlayerMapX = mapX;
                    snapshot.PlayerMapY = mapY;
                    snapshot.HasTarget = result[5] == "1";
                    snapshot.TargetName = result[6];
                    snapshot.TargetDead = result[7] == "1";
                    snapshot.TargetFriendly = result[8] == "1";
                    snapshot.MerchantOpen = result[9] == "1";
                    snapshot.GossipOpen = result[10] == "1";
                }

                return snapshot;
            }
            catch
            {
                return new GuideLuaSnapshot();
            }
        }

        string GetZoneCalibrationKey(GuideLuaSnapshot snapshot)
        {
            var zone = snapshot?.ZoneText;
            if (string.IsNullOrEmpty(zone))
                zone = step.Zone;
            if (string.IsNullOrEmpty(zone))
                zone = ObjectManager.MapId.ToString();
            return zone;
        }

        ZoneCalibrationState GetOrCreateZoneCalibrationState(GuideLuaSnapshot snapshot)
        {
            var key = GetZoneCalibrationKey(snapshot);
            if (!zoneCalibrationStates.TryGetValue(key, out var state))
            {
                state = new ZoneCalibrationState { ZoneKey = key, Confidence = SmartMoveConfidence.None };
                zoneCalibrationStates[key] = state;
            }

            return state;
        }

        void RecordPlayerCalibrationAnchor(GuideLuaSnapshot snapshot)
        {
            if (snapshot == null || snapshot.PlayerMapX <= 0 || snapshot.PlayerMapY <= 0)
                return;

            var state = GetOrCreateZoneCalibrationState(snapshot);
            if (state.Anchors.Count > 0)
            {
                var last = state.Anchors[state.Anchors.Count - 1];
                if (Math.Abs(last.MapX - snapshot.PlayerMapX) < 0.001f &&
                    Math.Abs(last.MapY - snapshot.PlayerMapY) < 0.001f &&
                    Math.Abs(last.WorldX - player.Position.X) < 1f &&
                    Math.Abs(last.WorldY - player.Position.Y) < 1f)
                {
                    return;
                }
            }

            state.Anchors.Add(new ZoneCalibrationAnchor
            {
                MapX = snapshot.PlayerMapX,
                MapY = snapshot.PlayerMapY,
                WorldX = player.Position.X,
                WorldY = player.Position.Y,
                Source = CalibrationAnchorSource.Player,
                RecordedAtUtc = DateTime.UtcNow
            });

            while (state.Anchors.Count > 8)
                state.Anchors.RemoveAt(0);
            RecomputeZoneCalibrationState(state);
        }

        void RefreshSmartMoveSnapshot()
        {
            luaSnapshotTick++;
            if (lastLuaSnapshot == null || luaSnapshotTick >= 10)
            {
                lastLuaSnapshot = CaptureLuaSnapshot();
                RecordPlayerCalibrationAnchor(lastLuaSnapshot);
                luaSnapshotTick = 0;
            }
        }

        GuideMovementContext BuildMovementContext(Position target, string context)
        {
            var currentDistance = target == null ? 0f : player.Position.DistanceTo(target);
            string distanceTrend = "stable";
            if (lastMovementDistance.HasValue)
            {
                var delta = currentDistance - lastMovementDistance.Value;
                if (delta < -0.5f)
                    distanceTrend = "better";
                else if (delta > 0.5f)
                    distanceTrend = "worse";
            }

            return new GuideMovementContext
            {
                StepIndex = step.StepIndex,
                StepKind = GetStepKind(),
                TargetName = context,
                RawGuideWaypoint = currentWaypointIndex < step.Waypoints.Count ? step.Waypoints[currentWaypointIndex] : step.Waypoints.FirstOrDefault(),
                CurrentWorldTarget = target,
                CurrentDistance = currentDistance,
                LastDistance = lastMovementDistance,
                DistanceTrend = distanceTrend,
                PathFailCount = pathFailureCount,
                DirectFallbackCount = directFallbackCount
            };
        }

        static string GetWaypointSignature(GuideWaypoint waypoint)
        {
            if (waypoint == null)
                return null;

            return $"{waypoint.Zone}:{waypoint.MapX:F2}:{waypoint.MapY:F2}";
        }

        void MarkWaypointAsProblematic(ZoneCalibrationState state, GuideWaypoint waypoint, string reason)
        {
            if (state == null || waypoint == null)
                return;

            var signature = GetWaypointSignature(waypoint);
            if (string.IsNullOrEmpty(signature))
                return;

            if (!state.BadWaypointCounts.ContainsKey(signature))
                state.BadWaypointCounts[signature] = 0;

            state.BadWaypointCounts[signature]++;
            state.LastConfidenceReason = reason;
        }

        bool IsWaypointRememberedAsBad(ZoneCalibrationState state, GuideWaypoint waypoint)
        {
            if (state == null || waypoint == null)
                return false;

            var signature = GetWaypointSignature(waypoint);
            return !string.IsNullOrEmpty(signature) &&
                   state.BadWaypointCounts.TryGetValue(signature, out var count) &&
                   count >= 2;
        }

        void RememberReliableTransform(ZoneCalibrationState state, string reason)
        {
            if (state == null || !state.OffsetX.HasValue || !state.OffsetY.HasValue)
                return;

            state.LastReliableOffsetX = state.OffsetX;
            state.LastReliableOffsetY = state.OffsetY;
            state.LastConfidenceReason = reason;
        }

        static SmartMoveConfidence LowerConfidence(SmartMoveConfidence confidence, int amount = 1)
        {
            var value = Math.Max((int)SmartMoveConfidence.None, (int)confidence - amount);
            return (SmartMoveConfidence)value;
        }

        SmartMoveConfidence GetEffectiveConfidence(ZoneCalibrationState state)
        {
            if (state == null)
                return SmartMoveConfidence.None;

            var confidence = state.Confidence;

            if (state.ResidualError >= 90f)
                confidence = SmartMoveConfidence.None;
            else if (state.ResidualError >= 55f)
                confidence = LowerConfidence(confidence, 2);
            else if (state.ResidualError >= 30f)
                confidence = LowerConfidence(confidence, 1);

            if (state.ConfidencePenalty >= 5)
                confidence = LowerConfidence(confidence, 2);
            else if (state.ConfidencePenalty >= 2)
                confidence = LowerConfidence(confidence, 1);

            return confidence;
        }

        void ApplyConfidencePenalty(ZoneCalibrationState state, int amount, string reason)
        {
            if (state == null)
                return;

            state.ConfidencePenalty = Math.Min(6, state.ConfidencePenalty + Math.Max(1, amount));
            state.LastConfidenceReason = reason;
        }

        void ApplyConfidenceReward(ZoneCalibrationState state, int amount, string reason)
        {
            if (state == null)
                return;

            state.ConfidencePenalty = Math.Max(0, state.ConfidencePenalty - Math.Max(1, amount));
            state.LastConfidenceReason = reason;
            if (state.OffsetX.HasValue && state.OffsetY.HasValue && GetEffectiveConfidence(state) >= SmartMoveConfidence.Medium)
                RememberReliableTransform(state, reason);
        }

        void RecomputeZoneCalibrationState(ZoneCalibrationState state)
        {
            if (state == null)
                return;

            if (state.Anchors.Count == 0)
            {
                state.Confidence = SmartMoveConfidence.None;
                state.OffsetX = null;
                state.OffsetY = null;
                state.ResidualError = 0f;
                state.LastConfidenceReason = "no anchors";
                return;
            }

            var samples = new List<Tuple<float, float>>();
            foreach (var anchor in state.Anchors)
            {
                var raw = CoordinateConverter.MapPercentToWorld(state.ZoneKey, anchor.MapX, anchor.MapY, 0f, null, null);
                if (raw == null)
                    continue;

                samples.Add(Tuple.Create(anchor.WorldX - raw.X, anchor.WorldY - raw.Y));
            }

            if (samples.Count == 0)
            {
                state.Confidence = SmartMoveConfidence.None;
                state.OffsetX = null;
                state.OffsetY = null;
                state.ResidualError = 0f;
                state.LastConfidenceReason = "no usable anchors";
                return;
            }

            var avgX = (float)samples.Average(s => s.Item1);
            var avgY = (float)samples.Average(s => s.Item2);
            var residual = (float)samples.Average(s =>
            {
                var dx = s.Item1 - avgX;
                var dy = s.Item2 - avgY;
                return Math.Sqrt(dx * dx + dy * dy);
            });

            state.OffsetX = avgX;
            state.OffsetY = avgY;
            state.ResidualError = residual;

            if (samples.Count >= 3 && residual <= 15f)
                state.Confidence = SmartMoveConfidence.High;
            else if (samples.Count >= 2 && residual <= 35f)
                state.Confidence = SmartMoveConfidence.Medium;
            else
                state.Confidence = SmartMoveConfidence.Low;

            state.LastConfidenceReason = $"anchors={samples.Count}, residual={residual:F1}, penalty={state.ConfidencePenalty}";
            if (GetEffectiveConfidence(state) >= SmartMoveConfidence.Medium)
                RememberReliableTransform(state, "recomputed reliable transform");
        }

        void UpdateMovementTrend(float currentDistance, string targetKey)
        {
            if (!string.Equals(lastMovementTargetKey, targetKey, StringComparison.Ordinal))
            {
                lastMovementTargetKey = targetKey;
                lastMovementDistance = currentDistance;
                bestMovementDistance = currentDistance;
                stagnantMovementTicks = 0;
                noProgressTicks = 0;
                return;
            }

            if (lastMovementDistance.HasValue)
            {
                if (currentDistance >= lastMovementDistance.Value - 0.5f)
                    stagnantMovementTicks++;
                else
                    stagnantMovementTicks = 0;
            }

            if (!bestMovementDistance.HasValue || currentDistance < bestMovementDistance.Value - 1.5f)
            {
                bestMovementDistance = currentDistance;
                noProgressTicks = 0;
            }
            else
            {
                noProgressTicks++;
            }

            lastMovementDistance = currentDistance;
        }

        void LogSmartMoveDecision(SmartMoveDecision decision, GuideMovementContext context)
        {
            if (decision == null || context == null)
                return;

            var calibrationState = GetOrCreateZoneCalibrationState(lastLuaSnapshot);
            var waypointText = context.RawGuideWaypoint != null
                ? $"{context.RawGuideWaypoint.Zone}({context.RawGuideWaypoint.MapX:F2},{context.RawGuideWaypoint.MapY:F2})"
                : "-";
            var targetText = context.CurrentWorldTarget != null
                ? $"{context.CurrentWorldTarget.X:F2},{context.CurrentWorldTarget.Y:F2},{context.CurrentWorldTarget.Z:F2}"
                : "-";
            var summary =
                $"mode={decision.Mode} conf={decision.Confidence} stepKind={context.StepKind} reason={decision.Reason} " +
                $"target={decision.ChosenTarget} dist={context.CurrentDistance:F1} trend={context.DistanceTrend} " +
                $"pathFails={context.PathFailCount} directFallbacks={context.DirectFallbackCount} " +
                $"residual={calibrationState.ResidualError:F1} penalty={calibrationState.ConfidencePenalty} " +
                $"badWps={calibrationState.BadWaypointCounts.Count} raw={waypointText} world={targetText}";

            if (lastSmartMoveMode != decision.Mode || !string.Equals(lastSmartMoveSummary, summary, StringComparison.Ordinal))
            {
                log($"[GuideMe] SmartMove: {summary}");
                lastSmartMoveMode = decision.Mode;
                lastSmartMoveSummary = summary;
            }
        }

        void UpdateMovingToNpc()
        {
            targetNpc = RefreshTrackedNpc();
            if (targetNpc == null || targetNpc.Health <= 0)
            {
                phase = Phase.FindingNpc;
                waitTicks = 0;
                return;
            }

            if (player.Position.DistanceTo(targetNpc.Position) < NPC_INTERACT_DISTANCE)
            {
                player.StopAllMovement();
                log($"[GuideMe] Close to {step.TargetNpcName}, interacting...");
                phase = Phase.Interacting;
                interactAttempts = 0;
                return;
            }

            if (IsInteractionStep() &&
                TryAcquireLuaTargetByName(step.TargetNpcName) &&
                (stagnantMovementTicks >= 8 || noProgressTicks >= 10 || player.Position.DistanceTo(targetNpc.Position) > 40f))
            {
                ApplyConfidencePenalty(GetOrCreateZoneCalibrationState(lastLuaSnapshot), 1, "tracked NPC position disagreed with nearby live target");
                player.StopAllMovement();
                log($"[GuideMe] SmartMove: nearby {step.TargetNpcName} acquired via Lua during movement; switching to interaction");
                phase = Phase.Interacting;
                interactAttempts = 0;
                waitTicks = 0;
                return;
            }

            if (stagnantMovementTicks >= 20 &&
                player.Position.DistanceTo(targetNpc.Position) < 15f &&
                IsLuaTargetMatching(step.TargetNpcName))
            {
                player.StopAllMovement();
                log($"[GuideMe] SmartMove: movement stalled near {step.TargetNpcName}, attempting direct interaction");
                phase = Phase.Interacting;
                interactAttempts = 0;
                return;
            }

            CheckStuck();

            MoveTowardWithPathFallback(targetNpc.Position, $"NPC {step.TargetNpcName}", 60f);
        }

        void UpdateInteracting()
        {
            if (interactAttempts >= MAX_INTERACT_ATTEMPTS)
            {
                if (vendorErrandActive)
                    CancelVendorErrand("Vendor interaction failed.");
                else
                {
                    log("[GuideMe] Max interact attempts reached");
                    phase = Phase.Done;
                }
                return;
            }

            if (!vendorErrandActive && string.IsNullOrEmpty(step.TargetNpcName) == false)
            {
                InteractWithTargetNpcByName();
                interactAttempts++;
                waitTicks = 0;
                phase = Phase.WaitingForDialog;
                return;
            }

            targetNpc = RefreshTrackedNpc();
            if (targetNpc == null)
            {
                phase = vendorErrandActive ? Phase.FindingVendor : Phase.FindingNpc;
                waitTicks = 0;
                return;
            }

            InteractWithTargetNpc();
            interactAttempts++;
            waitTicks = 0;
            phase = Phase.WaitingForDialog;
        }

        void InteractWithTargetNpcByName()
        {
            player.StopAllMovement();
            var npcName = EscapeLuaString(step.TargetNpcName);
            Functions.LuaCall($@"
                TargetByName('{npcName}', true)
                if UnitExists('target') and UnitName('target') == '{npcName}' and not UnitIsDead('target') then
                    InteractUnit('target')
                end
            ");
        }

        bool TryAcquireLuaTargetByName(string npcName)
        {
            if (string.IsNullOrEmpty(npcName))
                return false;

            try
            {
                var escaped = EscapeLuaString(npcName);
                var result = Functions.LuaCallWithResult($@"
                    TargetByName('{escaped}', true)
                    {{0}} = (UnitExists('target') and UnitName('target') == '{escaped}' and not UnitIsDead('target')) and '1' or '0'
                ");
                return result.Length > 0 && result[0] == "1";
            }
            catch
            {
                return false;
            }
        }

        void InteractWithTargetNpc()
        {
            player.StopAllMovement();
            player.SetTarget(targetNpc.Guid);

            // Raw object Interact() has been unstable here on 3.3.5 in GuideMe flows.
            // Target + Lua interaction is slower but materially safer.
            Functions.LuaCall(@"
                if UnitExists('target') and not UnitIsDead('target') then
                    InteractUnit('target')
                end
            ");
        }

        WoWUnit RefreshTrackedNpc()
        {
            if (targetNpcGuid != 0)
            {
                var npcByGuid = ObjectManager.Units.FirstOrDefault(u => u.Guid == targetNpcGuid && u.Health > 0);
                if (npcByGuid != null)
                    return npcByGuid;
            }

            if (!string.IsNullOrEmpty(step.TargetNpcName))
            {
                var npcByName = FindNpcByName(step.TargetNpcName);
                if (npcByName != null)
                    targetNpcGuid = npcByName.Guid;
                return npcByName;
            }

            return null;
        }

        static string EscapeLuaString(string value)
        {
            return string.IsNullOrEmpty(value)
                ? string.Empty
                : value.Replace("\\", "\\\\").Replace("'", "\\'");
        }

        bool IsLuaTargetMatching(string npcName)
        {
            if (string.IsNullOrEmpty(npcName))
                return false;

            try
            {
                var escaped = EscapeLuaString(npcName);
                var result = Functions.LuaCallWithResult(
                    $"{{0}} = (UnitExists('target') and UnitName('target') == '{escaped}' and not UnitIsDead('target')) and '1' or '0'");
                return result.Length > 0 && result[0] == "1";
            }
            catch
            {
                return false;
            }
        }

        void UpdateWaitingForDialog()
        {
            waitTicks++;

            if (waitTicks < 10) return; // wait ~1 second

            // If this step has .vendor, or this is a temporary sell run, sell items first
            if (vendorErrandActive || step.IsVendor)
            {
                phase = Phase.SellingItems;
                waitTicks = 0;
                sellItemIndex = 0;
                itemsToSell = null; // will be populated on first tick
                return;
            }

            // If this step has .home, try to set hearthstone via innkeeper gossip
            if (step.IsSetHome)
            {
                phase = Phase.SettingHome;
                waitTicks = 0;
                return;
            }

            if (step.QuestActions.Count > 0)
            {
                questActionIndex = 0;
                waitTicks = 0;
                phase = Phase.ProcessingQuests;
            }
            else
            {
                phase = Phase.Done;
            }
        }

        void UpdateProcessingQuests()
        {
            if (questActionIndex >= step.QuestActions.Count)
            {
                Functions.LuaCall("CloseQuest()");
                Functions.LuaCall("CloseGossip()");
                // If .home is also on this step, do it after quests
                if (step.IsSetHome)
                {
                    phase = Phase.SettingHome;
                    waitTicks = 0;
                }
                else if (HasInteractiveUseItem())
                {
                    phase = Phase.UsingQuestItem;
                    waitTicks = 0;
                }
                else
                    phase = Phase.Done;
                return;
            }

            waitTicks++;
            var qa = step.QuestActions[questActionIndex];

            switch (questSubPhase)
            {
                // --- Phase 0: Pre-check + gossip select ---
                case 0:
                    if (waitTicks == 1)
                    {
                        if (qa.Action == "accept")
                        {
                            if (IsQuestInLog(qa.QuestId))
                            {
                                log($"[GuideMe] Quest {qa.QuestId} already in log, skipping accept");
                                AdvanceQuestAction();
                                return;
                            }
                            if (IsQuestFlaggedCompleted(qa.QuestId))
                            {
                                log($"[GuideMe] Quest {qa.QuestId} already completed, skipping accept");
                                AdvanceQuestAction();
                                return;
                            }
                        }
                        else if (qa.Action == "turnin")
                        {
                            if (!IsQuestInLog(qa.QuestId))
                            {
                                log($"[GuideMe] Quest {qa.QuestId} not in log, skipping turnin");
                                AdvanceQuestAction();
                                return;
                            }
                        }
                        else if (qa.Action == "complete")
                        {
                            if (IsQuestInLog(qa.QuestId))
                                log($"[GuideMe] Quest {qa.QuestId} in progress");
                            else
                                log($"[GuideMe] Quest {qa.QuestId} not in log (complete check)");
                            AdvanceQuestAction();
                            return;
                        }
                    }

                    if (waitTicks == 2)
                    {
                        if (qa.Action == "accept")
                        {
                            SelectGossipQuestByTitle(qa, true);
                            log($"[GuideMe] Selecting quest to accept: {qa.QuestId}");
                        }
                        else if (qa.Action == "turnin")
                        {
                            SelectGossipQuestByTitle(qa, false);
                            log($"[GuideMe] Selecting quest to turn in: {qa.QuestId}");
                        }
                    }

                    if (waitTicks >= 3)
                    {
                        questSubPhase = 1;
                        waitTicks = 0;
                    }
                    break;

                // --- Phase 1: Poll for panel + act ---
                case 1:
                    if (waitTicks > 25)
                    {
                        // Timeout: panel never appeared, retry interaction
                        log($"[GuideMe] Quest {qa.QuestId} panel timeout; retrying interaction");
                        questSubPhase = 0;
                        waitTicks = 0;
                        interactAttempts = 0;
                        phase = Phase.Interacting;
                        return;
                    }

                    var panel = NpcInteractionHelper.DetectActivePanel();

                    if (qa.Action == "accept")
                    {
                        if (panel == NpcInteractionHelper.QuestPanel.Detail)
                        {
                            Functions.LuaCall("AcceptQuest()");
                            InvalidateQuestStateCache();
                            log($"[GuideMe] Accepting quest {qa.QuestId}: {qa.Description}");
                            questSubPhase = 3;
                            waitTicks = 0;
                        }
                    }
                    else if (qa.Action == "turnin")
                    {
                        if (panel == NpcInteractionHelper.QuestPanel.Progress)
                        {
                            Functions.LuaCall("CompleteQuest()");
                            InvalidateQuestStateCache();
                            log($"[GuideMe] Completing quest {qa.QuestId}: {qa.Description}");
                            questSubPhase = 2;
                            waitTicks = 0;
                        }
                        else if (panel == NpcInteractionHelper.QuestPanel.Reward)
                        {
                            // Auto-complete quest — progress panel was skipped
                            NpcInteractionHelper.SelectBestRewardBatch(player.Class, log);
                            InvalidateQuestStateCache();
                            questSubPhase = 3;
                            waitTicks = 0;
                        }
                    }
                    break;

                // --- Phase 2: Wait for reward panel (turnin only) ---
                case 2:
                    if (waitTicks > 20)
                    {
                        log($"[GuideMe] Quest {qa.QuestId} reward panel timeout; retrying interaction");
                        questSubPhase = 0;
                        waitTicks = 0;
                        interactAttempts = 0;
                        phase = Phase.Interacting;
                        return;
                    }

                    var rewardPanel = NpcInteractionHelper.DetectActivePanel();
                    if (rewardPanel == NpcInteractionHelper.QuestPanel.Reward)
                    {
                        NpcInteractionHelper.SelectBestRewardBatch(player.Class, log);
                        InvalidateQuestStateCache();
                        questSubPhase = 3;
                        waitTicks = 0;
                    }
                    break;

                // --- Phase 3: Verify action ---
                case 3:
                    if (waitTicks < 3) return; // min wait for server response

                    if (qa.Action == "accept" && !IsQuestInLog(qa.QuestId))
                    {
                        if (!lastQuestDialogMatched && !IsQuestActuallyOffered(qa))
                        {
                            log($"[GuideMe] Quest {qa.QuestId} is not offered by the current dialog; skipping accept action");
                            AdvanceQuestAction();
                            return;
                        }

                        log($"[GuideMe] Quest {qa.QuestId} accept failed verification; retrying interaction");
                        questSubPhase = 0;
                        waitTicks = 0;
                        interactAttempts = 0;
                        phase = Phase.Interacting;
                        return;
                    }

                    AdvanceQuestAction();
                    break;
            }
        }

        void AdvanceQuestAction()
        {
            questActionIndex++;
            questSubPhase = 0;
            waitTicks = 0;

            if (questActionIndex < step.QuestActions.Count)
            {
                // Close current dialog, re-interact for next quest action
                Functions.LuaCall("CloseQuest()");
                Functions.LuaCall("CloseGossip()");

                if (targetNpc != null)
                {
                    interactAttempts = 0;
                    phase = Phase.Interacting;
                }
            }
        }

        /// <summary>
        /// Try to select the correct quest from gossip by matching quest titles instead of just index 1.
        /// Falls back to selecting first available/active.
        /// </summary>
        void SelectGossipQuestByTitle(GuideQuestAction qa, bool isAccept)
        {
            lastQuestDialogMatched = false;
            lastQuestDialogHadEntries = false;
            var expectedTitle = NormalizeQuestActionTitle(qa.Description);

            if (isAccept)
            {
                var result = Functions.LuaCallWithResult($@"
                    local expected = '{EscapeLuaString(expectedTitle)}'
                    local matched = '0'
                    local hadEntries = '0'
                    local n = GetNumGossipAvailableQuests()
                    if n and n > 0 then
                        hadEntries = '1'
                        local quests = {{ GetGossipAvailableQuests() }}
                        for i = 1, n do
                            local base = (i - 1) * 7
                            local title = quests[base + 1] or ''
                            local normalized = string.lower(title:gsub('^Accept%s+', ''))
                            if expected ~= '' and normalized == expected then
                                SelectGossipAvailableQuest(i)
                                matched = '1'
                                break
                            end
                        end
                        if matched ~= '1' and expected == '' then
                            SelectGossipAvailableQuest(1)
                            matched = '1'
                        end
                    end
                    local questTitle = GetTitleText and GetTitleText() or ''
                    if matched ~= '1' and expected ~= '' and string.lower((questTitle or ''):gsub('^Accept%s+', '')) == expected then
                        matched = '1'
                    end
                    {{0}} = matched
                    {{1}} = hadEntries
                ");
                lastQuestDialogMatched = result.Length > 0 && result[0] == "1";
                lastQuestDialogHadEntries = result.Length > 1 && result[1] == "1";
            }
            else
            {
                var result = Functions.LuaCallWithResult($@"
                    local expected = '{EscapeLuaString(expectedTitle)}'
                    local matched = '0'
                    local hadEntries = '0'
                    local n = GetNumGossipActiveQuests()
                    if n and n > 0 then
                        hadEntries = '1'
                        local quests = {{ GetGossipActiveQuests() }}
                        for i = 1, n do
                            local base = (i - 1) * 6
                            local title = quests[base + 1] or ''
                            local normalized = string.lower(title:gsub('^[Tt]urn%s+[Ii]n%s+', ''))
                            if expected ~= '' and normalized == expected then
                                SelectGossipActiveQuest(i)
                                matched = '1'
                                break
                            end
                        end
                        if matched ~= '1' and expected == '' then
                            SelectGossipActiveQuest(1)
                            matched = '1'
                        end
                    end
                    local questTitle = GetTitleText and GetTitleText() or ''
                    if matched ~= '1' and expected ~= '' and string.lower((questTitle or ''):gsub('^[Tt]urn%s+[Ii]n%s+', '')) == expected then
                        matched = '1'
                    end
                    {{0}} = matched
                    {{1}} = hadEntries
                ");
                lastQuestDialogMatched = result.Length > 0 && result[0] == "1";
                lastQuestDialogHadEntries = result.Length > 1 && result[1] == "1";
            }
        }

        static string NormalizeQuestActionTitle(string description)
        {
            if (string.IsNullOrWhiteSpace(description))
                return string.Empty;

            var normalized = description.Trim();
            if (normalized.StartsWith("Accept ", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(7);
            else if (normalized.StartsWith("Turn in ", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(8);
            return normalized.Trim().ToLowerInvariant();
        }

        bool IsQuestActuallyOffered(GuideQuestAction qa)
        {
            try
            {
                var expectedTitle = NormalizeQuestActionTitle(qa.Description);
                var result = Functions.LuaCallWithResult($@"
                    local expected = '{EscapeLuaString(expectedTitle)}'
                    local offered = '0'
                    local detailTitle = GetTitleText and GetTitleText() or ''
                    if expected ~= '' and string.lower((detailTitle or ''):gsub('^Accept%s+', '')) == expected then
                        offered = '1'
                    end
                    local n = GetNumGossipAvailableQuests()
                    if offered ~= '1' and n and n > 0 then
                        local quests = {{ GetGossipAvailableQuests() }}
                        for i = 1, n do
                            local base = (i - 1) * 7
                            local title = quests[base + 1] or ''
                            if expected ~= '' and string.lower(title:gsub('^Accept%s+', '')) == expected then
                                offered = '1'
                                break
                            end
                        end
                    end
                    {{0}} = offered
                ");
                return result.Length > 0 && result[0] == "1";
            }
            catch
            {
                return lastQuestDialogHadEntries || lastQuestDialogMatched;
            }
        }

        void UpdateSellingItems()
        {
            waitTicks++;

            // First tick: open merchant frame via gossip and build sell list
            if (waitTicks == 1)
            {
                // Try to open vendor frame via gossip (NPC may show gossip first)
                Functions.LuaCall(@"
                    local n = GetNumGossipOptions()
                    if n and n > 0 then
                        local opts = { GetGossipOptions() }
                        for i = 1, n do
                            local idx = (i - 1) * 2 + 2
                            if opts[idx] == 'vendor' then
                                SelectGossipOption(i)
                                return
                            end
                        end
                    end");
                return;
            }

            if (waitTicks == 8)
            {
                // Build list of items to sell (grey + white junk, skip quest/hearthstone/food)
                itemsToSell = GetSellableItems();

                if (itemsToSell.Count == 0)
                {
                    log("[GuideMe] No items to sell");
                    AfterVendor();
                    return;
                }

                log($"[GuideMe] Selling {itemsToSell.Count} items...");
                sellItemIndex = 0;
                return;
            }

            if (waitTicks > 8 && itemsToSell != null && sellItemIndex < itemsToSell.Count)
            {
                if (waitTicks % 2 == 0) // sell one item every ~200ms
                {
                    var item = itemsToSell[sellItemIndex];
                    if (targetNpc != null)
                    {
                        Functions.SellItemByGuid((uint)item.StackCount, targetNpc.Guid, item.Guid);
                        log($"[GuideMe] Sold: {item.Info.Name} x{item.StackCount}");
                    }
                    sellItemIndex++;

                    if (sellItemIndex >= itemsToSell.Count)
                    {
                        log($"[GuideMe] Finished selling {itemsToSell.Count} items");
                        waitTicks = 0;
                        AfterVendor();
                    }
                }
                return;
            }

            // Safety timeout
            if (waitTicks > 200)
            {
                log("[GuideMe] Vendor timeout, moving on");
                AfterVendor();
            }
        }

        void AfterVendor()
        {
            Functions.LuaCall("CloseMerchant()");
            Functions.LuaCall("CloseGossip()");

            if (vendorErrandActive)
            {
                targetNpc = null;
                waitTicks = 0;
                phase = Phase.ReturningFromVendor;
                return;
            }

            if (step.IsSetHome)
            {
                // Re-interact for home setting
                if (targetNpc != null)
                {
                    interactAttempts = 0;
                    phase = Phase.Interacting;
                    // Clear vendor flag so next dialog goes to home/quests
                    step.IsVendor = false;
                }
                else
                    phase = Phase.Done;
            }
            else if (step.QuestActions.Count > 0)
            {
                // Re-interact for quest actions
                if (targetNpc != null)
                {
                    interactAttempts = 0;
                    phase = Phase.Interacting;
                    step.IsVendor = false;
                }
                else
                {
                    questActionIndex = 0;
                    waitTicks = 0;
                    phase = Phase.ProcessingQuests;
                }
            }
            else if (HasInteractiveUseItem())
            {
                phase = Phase.UsingQuestItem;
                waitTicks = 0;
            }
            else
                phase = Phase.Done;
        }

        void UpdateSettingHome()
        {
            waitTicks++;
            if (waitTicks == 1)
            {
                // Click "Make this inn your home" in gossip
                Functions.LuaCall("SelectGossipOption(1)");
                log("[GuideMe] Setting hearthstone location...");
            }
            else if (waitTicks == 10)
            {
                // Confirm the popup
                Functions.LuaCall("StaticPopup1Button1:Click()");
                log("[GuideMe] Confirmed hearthstone binding");
            }
            else if (waitTicks >= 15)
            {
                Functions.LuaCall("CloseGossip()");
                phase = Phase.Done;
            }
        }

        /// <summary>
        /// Use Hearthstone: stop movement, use item 6948, wait for 10s cast, then done.
        /// </summary>
        void UpdateUsingHearthstone()
        {
            waitTicks++;

            if (waitTicks == 1)
            {
                player.StopAllMovement();
                // Double-check CD at cast time
                if (IsHearthstoneOnCooldown())
                {
                    log("[GuideMe] Hearthstone on cooldown, skipping");
                    phase = Phase.Done;
                    return;
                }
                log("[GuideMe] Casting Hearthstone...");
                Functions.LuaCall("UseItemByName('Hearthstone')");
            }
            else if (waitTicks == 5)
            {
                // Retry in case first attempt didn't work (was moving/in combat)
                if (!player.IsCasting)
                {
                    player.StopAllMovement();
                    Functions.LuaCall("UseItemByName('Hearthstone')");
                }
            }
            else if (waitTicks > 10 && waitTicks < 150)
            {
                // Wait for cast to finish (~10 seconds = 100 ticks)
                // Also wait extra for loading screen after teleport
                if (!player.IsCasting && waitTicks > 20)
                {
                    log("[GuideMe] Hearthstone cast finished");
                    phase = Phase.Done;
                }
            }
            else if (waitTicks >= 150)
            {
                log("[GuideMe] Hearthstone timeout");
                phase = Phase.Done;
            }
        }

        /// <summary>
        /// Grind nearby hostile mobs until player reaches the required level.
        /// Re-uses the same combat logic as GrindingObjective.
        /// </summary>
        void UpdateGrindingForLevel()
        {
            grindReturnPhase = Phase.GrindingForLevel;

            // Check if level requirement now met
            objectiveCheckCooldown++;
            if (objectiveCheckCooldown >= 10 || objectiveCheckCooldown == 1)
            {
                objectiveCheckCooldown = 0;
                var currentLevel = GetPlayerLevel();
                if (currentLevel >= step.RequiredLevel)
                {
                    log($"[GuideMe] Reached level {currentLevel}, continuing step");
                    player.StopAllMovement();
                    // Re-initialize the step flow now that we meet the level req
                    BuildWorldWaypoints();
                    currentWaypointIndex = 0;
                    if (worldWaypoints.Count > 0)
                        phase = Phase.Navigating;
                    else if (!string.IsNullOrEmpty(step.TargetNpcName))
                        phase = Phase.FindingNpc;
                    else if (step.QuestActions.Count > 0)
                        phase = Phase.ProcessingQuests;
                    else
                        phase = Phase.Done;
                    return;
                }
            }

            // Check aggro
            var aggressor = FindAggressor();
            if (aggressor != null)
            {
                grindTarget = aggressor;
                phase = Phase.Fighting;
                fightTicks = 0;
                return;
            }

            if (TryStartVendorErrand())
                return;

            // Find any hostile mob nearby to grind
            grindTarget = FindLevelGrindMob();

            if (grindTarget != null)
            {
                grindSearchTicks = 0;
                log($"[GuideMe] Level grind target: {grindTarget.Name} L{grindTarget.Level} ({player.Position.DistanceTo(grindTarget.Position):F0}y)");
                phase = Phase.MovingToGrindMob;
                return;
            }

            // Wander toward waypoints to find mobs
            grindSearchTicks++;
            if (grindSearchTicks > GRIND_SEARCH_TIMEOUT && worldWaypoints.Count > 0)
            {
                grindWaypointIndex = (grindWaypointIndex + 1) % worldWaypoints.Count;
                var wanderTarget = worldWaypoints[grindWaypointIndex];
                if (player.Position.DistanceTo(wanderTarget) > 10f)
                {
                    var nextWp = Navigation.GetNextWaypoint(mapId, player.Position, wanderTarget, false);
                    player.MoveToward(nextWp);
                }
                grindSearchTicks = 0;
            }
        }

        void UpdateUsingQuestItem()
        {
            waitTicks++;

            if (interactiveUseBaselineItemCount < 0)
                interactiveUseBaselineItemCount = GetItemCount(step.UseItemId);

            if (IsInteractiveUseComplete())
            {
                log("[GuideMe] Interactive item objective complete.");
                phase = Phase.Done;
                return;
            }

            var itemCount = GetItemCount(step.UseItemId);
            if (itemCount <= 0)
            {
                log($"[GuideMe] Interactive item {step.UseItemId} is missing, skipping use step.");
                phase = Phase.Done;
                return;
            }

            var progressSnapshot = GetInteractiveUseProgressSnapshot();
            if (!string.IsNullOrEmpty(progressSnapshot) && progressSnapshot != lastInteractiveProgressSnapshot)
            {
                lastInteractiveProgressSnapshot = progressSnapshot;
                log($"[GuideMe] Interactive progress: {progressSnapshot}");
            }

            if (interactiveUseAttempts >= 6)
            {
                log($"[GuideMe] Interactive item {step.UseItemId} did not change progress after repeated attempts.");
                phase = Phase.Done;
                return;
            }

            if (waitTicks == 1 || waitTicks >= 20)
            {
                player.StopAllMovement();

                if (!string.IsNullOrEmpty(step.TargetNpcName))
                    TryAcquireLuaTargetByName(step.TargetNpcName);

                if (TryUseItemById(step.UseItemId))
                {
                    interactiveUseAttempts++;
                    waitTicks = 2;
                    log($"[GuideMe] Using interactive item {step.UseItemId} (attempt {interactiveUseAttempts})");
                }
                else if (waitTicks >= 40)
                {
                    log($"[GuideMe] Could not use interactive item {step.UseItemId}.");
                    phase = Phase.Done;
                }
            }

            var itemCountAfter = GetItemCount(step.UseItemId);
            if (itemCountAfter < interactiveUseBaselineItemCount)
            {
                log($"[GuideMe] Interactive item {step.UseItemId} was consumed successfully.");
                interactiveUseBaselineItemCount = itemCountAfter;
                if (!step.HasGrindObjective && !step.IsQuestComplete)
                    phase = Phase.Done;
            }
        }

        string GetInteractiveUseProgressSnapshot()
        {
            var parts = new List<string>();
            var progress = GetGrindObjectiveProgressSummary();
            if (!string.IsNullOrEmpty(progress))
                parts.Add(progress);

            if (step.IsQuestComplete)
                parts.Add($"quest {step.IsQuestCompleteId}: {(AreAllQuestObjectivesComplete(step.IsQuestCompleteId) ? "complete" : "incomplete")}");

            parts.Add($"item {step.UseItemId}: {GetItemCount(step.UseItemId)}");
            return string.Join(" | ", parts.Where(p => !string.IsNullOrEmpty(p)));
        }

        bool IsInteractiveUseComplete()
        {
            if (step.HasGrindObjective)
                return IsGrindObjectiveComplete();

            if (step.IsQuestComplete)
                return AreAllQuestObjectivesComplete(step.IsQuestCompleteId);

            return false;
        }

        bool TryUseItemById(int itemId)
        {
            try
            {
                var result = Functions.LuaCallWithResult($@"
                    local used = '0'
                    for bag = 0, 4 do
                        for slot = 1, GetContainerNumSlots(bag) do
                            local id = GetContainerItemID(bag, slot)
                            if id and id == {itemId} then
                                UseContainerItem(bag, slot)
                                used = '1'
                                break
                            end
                        end
                        if used == '1' then
                            break
                        end
                    end
                    {{0}} = used
                ");
                return result.Length > 0 && result[0] == "1";
            }
            catch
            {
                return false;
            }
        }

        void UpdateTravelingToVendor()
        {
            if (!vendorErrandActive || vendorErrandNpc == null)
            {
                FinishVendorErrand(true);
                return;
            }

            var nearbyVendor = FindNpcByName(vendorErrandNpc.Name);
            if (nearbyVendor != null)
            {
                targetNpc = nearbyVendor;
                if (player.Position.DistanceTo(nearbyVendor.Position) < NPC_INTERACT_DISTANCE)
                {
                    player.StopAllMovement();
                    log($"[GuideMe] Close to vendor {vendorErrandNpc.Name}, interacting...");
                    phase = Phase.Interacting;
                    interactAttempts = 0;
                    return;
                }

                CheckStuck();
                var nextWaypoint = Navigation.GetNextWaypoint(ObjectManager.MapId, player.Position, nearbyVendor.Position, false);
                player.MoveToward(nextWaypoint);
                return;
            }

            if (player.Position.DistanceTo(vendorErrandNpc.Position) < 12f)
            {
                player.StopAllMovement();
                phase = Phase.FindingVendor;
                vendorSearchTicks = 0;
                return;
            }

            CheckStuck();
            var nextWp = Navigation.GetNextWaypoint(ObjectManager.MapId, player.Position, vendorErrandNpc.Position, false);
            player.MoveToward(nextWp);
        }

        void UpdateFindingVendor()
        {
            if (!vendorErrandActive || vendorErrandNpc == null)
            {
                FinishVendorErrand(true);
                return;
            }

            targetNpc = FindNpcByName(vendorErrandNpc.Name);
            if (targetNpc != null)
            {
                phase = Phase.TravelingToVendor;
                return;
            }

            vendorSearchTicks++;
            if (vendorSearchTicks > NPC_FIND_TIMEOUT)
                CancelVendorErrand($"Could not find vendor '{vendorErrandNpc.Name}'.");
        }

        void UpdateReturningFromVendor()
        {
            if (!vendorErrandActive)
            {
                phase = vendorErrandResumePhase;
                return;
            }

            if (vendorErrandReturnPosition == null)
            {
                FinishVendorErrand(true);
                return;
            }

            if (player.Position.DistanceTo(vendorErrandReturnPosition) < DEFAULT_REACH_DISTANCE + 2f)
            {
                log("[GuideMe] Returned to grind area.");
                FinishVendorErrand(true);
                return;
            }

            CheckStuck();
            var nextWaypoint = Navigation.GetNextWaypoint(ObjectManager.MapId, player.Position, vendorErrandReturnPosition, false);
            player.MoveToward(nextWaypoint);
        }

        bool TryStartVendorErrand()
        {
            if (!IsAutoVendorEnabled() || vendorErrandActive || player.IsInCombat)
                return false;

            if (!IsInventoryFullForVendorErrand())
            {
                vendorUnavailableLogged = false;
                vendorNoSellablesLogged = false;
                return false;
            }

            if (GetSellableItems().Count == 0)
            {
                vendorUnavailableLogged = false;
                if (!vendorNoSellablesLogged)
                {
                    log("[GuideMe] Inventory is full but no safe sellable items were found.");
                    vendorNoSellablesLogged = true;
                }
                return false;
            }

            vendorNoSellablesLogged = false;
            var vendor = FindNearestVendorNpc();
            if (vendor == null)
            {
                if (!vendorUnavailableLogged)
                {
                    log("[GuideMe] Inventory full but no nearby vendor is configured on this continent.");
                    vendorUnavailableLogged = true;
                }
                return false;
            }

            vendorUnavailableLogged = false;
            vendorErrandActive = true;
            vendorErrandNpc = vendor;
            vendorErrandReturnPosition = player.Position;
            vendorErrandResumePhase = grindReturnPhase;
            vendorSearchTicks = 0;
            targetNpc = null;
            interactAttempts = 0;
            waitTicks = 0;
            itemsToSell = null;
            sellItemIndex = 0;
            player.StopAllMovement();
            log($"[GuideMe] Inventory full. Going to vendor {vendor.Name} and returning.");
            phase = Phase.TravelingToVendor;
            return true;
        }

        bool IsAutoVendorEnabled()
        {
            try
            {
                return shouldAutoVendorWhenInventoryFull?.Invoke() ?? false;
            }
            catch
            {
                return false;
            }
        }

        bool IsInventoryFullForVendorErrand()
        {
            try
            {
                var result = Functions.LuaCallWithResult(@"
                    local free = 0
                    for bag = 0, 4 do
                        local slots, bagType = GetContainerNumFreeSlots(bag)
                        if slots and (not bagType or bagType == 0) then
                            free = free + slots
                        end
                    end
                    {0} = tostring(free)
                ");

                if (result.Length > 0 && int.TryParse(result[0], out var luaFreeSlots))
                    return luaFreeSlots <= 0;
            }
            catch
            {
            }

            return Inventory.CountFreeSlots(false) <= 0;
        }

        void CancelVendorErrand(string reason)
        {
            log($"[GuideMe] {reason}");
            FinishVendorErrand(true);
        }

        void FinishVendorErrand(bool resumeGrinding)
        {
            vendorErrandActive = false;
            vendorErrandNpc = null;
            vendorErrandReturnPosition = null;
            vendorSearchTicks = 0;
            vendorUnavailableLogged = false;
            vendorNoSellablesLogged = false;
            targetNpc = null;
            interactAttempts = 0;
            waitTicks = 0;
            itemsToSell = null;
            sellItemIndex = 0;
            phase = resumeGrinding ? vendorErrandResumePhase : Phase.Done;
        }

        Npc FindNearestVendorNpc()
        {
            var currentMapId = ObjectManager.MapId;
            var isHorde = IsPlayerHorde();

            var vendors = Repository.ListNpcs()
                .Where(n => n != null && n.Position != null)
                .Where(n => n.Repairs || n.IsInnkeeper || n.SellsAmmo)
                .Where(n => isHorde ? n.Horde : n.Alliance)
                .ToList();

            var sameMapVendor = vendors
                .Where(n =>
                {
                    var vendorMapId = CoordinateConverter.GetMapId(n.Zone);
                    return !vendorMapId.HasValue || vendorMapId.Value == currentMapId;
                })
                .OrderBy(n => player.Position.DistanceTo(n.Position))
                .FirstOrDefault();

            if (sameMapVendor != null)
                return sameMapVendor;

            return vendors
                .OrderBy(n => player.Position.DistanceTo(n.Position))
                .FirstOrDefault();
        }

        bool IsPlayerHorde()
        {
            try
            {
                var result = Functions.LuaCallWithResult("{0} = UnitFactionGroup('player')");
                return result.Length == 0 || !string.Equals(result[0], "Alliance", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }

        List<WoWItem> GetSellableItems()
        {
            return Inventory.GetAllItems()
                .Where(i => i.Info != null &&
                            i.Info.Name != "Hearthstone" &&
                            i.Info.ItemSubclass != ItemSubclass.FoodAndDrink &&
                            i.Info.ItemClass != ItemClass.Quest &&
                            i.Info.ItemClass != ItemClass.Container &&
                            (int)i.Quality < 2)
                .ToList();
        }

        WoWUnit FindNpcByName(string name)
        {
            return ObjectManager.Units
                .Where(u => u.Name != null &&
                            u.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                            u.Health > 0)
                .OrderBy(u => player.Position.DistanceTo(u.Position))
                .FirstOrDefault();
        }

        void TryCalibrateFromTargetNpc(WoWUnit npc)
        {
            if (npc == null || step.Waypoints.Count == 0)
                return;

            var referenceWaypoint = step.Waypoints[0];
            if (!CoordinateConverter.TryCalibrateZoneOffset(referenceWaypoint.Zone, referenceWaypoint.MapX, referenceWaypoint.MapY, npc.Position, out var offset))
                return;

            var state = GetOrCreateZoneCalibrationState(lastLuaSnapshot);
            state.OffsetX = offset.X;
            state.OffsetY = offset.Y;
            state.Anchors.Add(new ZoneCalibrationAnchor
            {
                MapX = referenceWaypoint.MapX,
                MapY = referenceWaypoint.MapY,
                WorldX = npc.Position.X,
                WorldY = npc.Position.Y,
                Source = CalibrationAnchorSource.Npc,
                RecordedAtUtc = DateTime.UtcNow
            });
            while (state.Anchors.Count > 8)
                state.Anchors.RemoveAt(0);
            state.SuccessfulCalibrationCount++;
            ApplyConfidenceReward(state, 2, $"npc calibration from {npc.Name}");
            RecomputeZoneCalibrationState(state);

            BuildWorldWaypoints();
            log($"[GuideMe] Calibrated zone '{referenceWaypoint.Zone}' offset to dX={offset.X:F2}, dY={offset.Y:F2} using NPC {npc.Name}");
            if (worldWaypoints.Count > currentWaypointIndex)
                log($"[GuideMe] Recalculated waypoint {currentWaypointIndex + 1}: {worldWaypoints[currentWaypointIndex]}");
        }

        void CheckStuck()
        {
            if (lastPosition != null && player.Position.DistanceTo(lastPosition) < 0.5f)
            {
                stuckCount++;
                if (stuckCount > 20)
                {
                    Functions.Jump();
                    stuckCount = 0;
                }
            }
            else
            {
                stuckCount = 0;
            }
            lastPosition = player.Position;
        }

        // --- Quest State Helpers ---

        /// <summary>
        /// Pre-filter quest actions: remove accepts for quests already in log/completed,
        /// remove turnins for quests not in log.
        /// </summary>
        void PreFilterQuestActions()
        {
            if (questActionsPreFiltered) return;
            questActionsPreFiltered = true;
            skippedQuestActionSummary = null;

            var original = new List<GuideQuestAction>(step.QuestActions);
            var skippedReasons = new List<string>();
            step.QuestActions.Clear();

            foreach (var qa in original)
            {
                if (qa.Action == "accept")
                {
                    if (IsQuestInLog(qa.QuestId))
                    {
                        log($"[GuideMe] Pre-skip: Quest {qa.QuestId} already in log");
                        skippedReasons.Add($"accept {qa.QuestId} already in log");
                        continue;
                    }
                    if (IsQuestFlaggedCompleted(qa.QuestId))
                    {
                        log($"[GuideMe] Pre-skip: Quest {qa.QuestId} already completed");
                        skippedReasons.Add($"accept {qa.QuestId} already completed");
                        continue;
                    }
                }
                else if (qa.Action == "turnin")
                {
                    if (!IsQuestInLog(qa.QuestId))
                    {
                        // Check if maybe it was already turned in (completed)
                        if (IsQuestFlaggedCompleted(qa.QuestId))
                        {
                            log($"[GuideMe] Pre-skip: Quest {qa.QuestId} already turned in");
                            skippedReasons.Add($"turnin {qa.QuestId} already turned in");
                            continue;
                        }
                        log($"[GuideMe] Pre-skip: Quest {qa.QuestId} not in log for turnin");
                        skippedReasons.Add($"turnin {qa.QuestId} not in log");
                        continue;
                    }
                }
                else if (qa.Action == "complete")
                {
                    // .complete checks are informational, keep them
                }
                step.QuestActions.Add(qa);
            }

            if (step.QuestActions.Count == 0 && skippedReasons.Count > 0)
                skippedQuestActionSummary = string.Join("; ", skippedReasons);
        }

        void MoveTowardWithPathFallback(Position target, string context, float directMoveDistance = 35f)
        {
            var movementContext = BuildMovementContext(target, context);
            UpdateMovementTrend(movementContext.CurrentDistance, context);
            var calibrationState = GetOrCreateZoneCalibrationState(lastLuaSnapshot);
            var confidence = GetEffectiveConfidence(calibrationState);
            var isGuideDrivenMovement = context.StartsWith("step ", StringComparison.OrdinalIgnoreCase) ||
                                        context.StartsWith("NPC ", StringComparison.OrdinalIgnoreCase);
            var isTransformedCoordinatePush = false;
            if (target != null && movementContext.RawGuideWaypoint != null)
            {
                var rawGuideTarget = CoordinateConverter.MapPercentToWorld(
                    movementContext.RawGuideWaypoint.Zone,
                    movementContext.RawGuideWaypoint.MapX,
                    movementContext.RawGuideWaypoint.MapY,
                    target.Z,
                    null,
                    null);
                if (rawGuideTarget != null)
                    isTransformedCoordinatePush = rawGuideTarget.DistanceTo(target) > 5f;
            }

            if (IsInteractionStep() &&
                !string.IsNullOrEmpty(step.TargetNpcName) &&
                movementContext.CurrentDistance > 35f &&
                TryAcquireLuaTargetByName(step.TargetNpcName))
            {
                ApplyConfidencePenalty(calibrationState, 1, "live NPC target was nearby while transformed push pointed elsewhere");
                MarkWaypointAsProblematic(calibrationState, movementContext.RawGuideWaypoint, "live NPC nearby contradicted transformed waypoint");
                LogSmartMoveDecision(
                    new SmartMoveDecision
                    {
                        Mode = SmartMoveMode.RecoveryStop,
                        Confidence = confidence,
                        Reason = "Live NPC target was reacquired nearby; abandoning suspicious world-position push.",
                        ChosenTarget = step.TargetNpcName
                    },
                    movementContext);
                player.StopAllMovement();
                phase = Phase.Interacting;
                interactAttempts = 0;
                waitTicks = 0;
                return;
            }

            if (isGuideDrivenMovement && isTransformedCoordinatePush && confidence == SmartMoveConfidence.Low && movementContext.CurrentDistance > 90f)
            {
                ApplyConfidencePenalty(calibrationState, 1, "low-confidence transformed travel blocked");
                MarkWaypointAsProblematic(calibrationState, movementContext.RawGuideWaypoint, "low-confidence transformed travel blocked");
                LogSmartMoveDecision(
                    new SmartMoveDecision
                    {
                        Mode = SmartMoveMode.RecoveryStop,
                        Confidence = confidence,
                        Reason = "Low calibration confidence blocks long blind travel; re-entering search/recovery.",
                        ChosenTarget = context
                    },
                    movementContext);
                player.StopAllMovement();
                if (IsInteractionStep())
                {
                    targetNpcGuid = 0;
                    targetNpc = null;
                    waitTicks = 0;
                    phase = Phase.FindingNpc;
                }
                else
                {
                    phase = Phase.Done;
                }
                return;
            }

            if (isGuideDrivenMovement && isTransformedCoordinatePush && confidence == SmartMoveConfidence.Medium && movementContext.CurrentDistance > 140f)
            {
                ApplyConfidencePenalty(calibrationState, 1, "medium-confidence transformed travel was too long");
                MarkWaypointAsProblematic(calibrationState, movementContext.RawGuideWaypoint, "medium-confidence transformed travel was too long");
                LogSmartMoveDecision(
                    new SmartMoveDecision
                    {
                        Mode = SmartMoveMode.RecoveryStop,
                        Confidence = confidence,
                        Reason = "Medium confidence only allows nearby transformed travel; stopping long coordinate push.",
                        ChosenTarget = context
                    },
                    movementContext);
                player.StopAllMovement();
                if (IsInteractionStep())
                {
                    targetNpcGuid = 0;
                    targetNpc = null;
                    waitTicks = 0;
                    phase = Phase.FindingNpc;
                }
                else
                {
                    phase = Phase.Done;
                }
                return;
            }

            if (!string.IsNullOrEmpty(step.TargetNpcName) &&
                (stagnantMovementTicks >= 20 || noProgressTicks >= 25) &&
                (step.QuestActions.Count > 0 || step.IsVendor || step.IsSetHome))
            {
                if (movementContext.CurrentDistance <= 25f)
                {
                    ApplyConfidencePenalty(calibrationState, 1, "interaction movement stalled near target");
                    directFallbackCount++;
                    LogSmartMoveDecision(
                        new SmartMoveDecision
                        {
                            Mode = SmartMoveMode.DirectToLiveTarget,
                            Confidence = confidence,
                            Reason = "Interaction step is stalled; forcing direct move to live target.",
                            ChosenTarget = context
                        },
                        movementContext);
                    player.MoveToward(target);
                    return;
                }

                LogSmartMoveDecision(
                    new SmartMoveDecision
                    {
                        Mode = SmartMoveMode.RecoveryStop,
                        Confidence = confidence,
                        Reason = "Interaction step is making no meaningful progress; switching back to NPC search.",
                        ChosenTarget = step.TargetNpcName
                    },
                    movementContext);
                player.StopAllMovement();
                ApplyConfidencePenalty(calibrationState, 2, "interaction movement made no meaningful progress");
                MarkWaypointAsProblematic(calibrationState, movementContext.RawGuideWaypoint, "interaction movement made no meaningful progress");
                targetNpcGuid = 0;
                targetNpc = null;
                waitTicks = 0;
                phase = Phase.FindingNpc;
                return;
            }

            try
            {
                var path = Navigation.CalculatePath(mapId, player.Position, target, false);
                if (path.Length > 1)
                {
                    pathFailureCount = 0;
                    if (movementContext.DistanceTrend == "better")
                        ApplyConfidenceReward(calibrationState, 1, "path movement improved distance");
                    LogSmartMoveDecision(
                        new SmartMoveDecision
                        {
                            Mode = confidence >= SmartMoveConfidence.Medium ? SmartMoveMode.TransformedWaypoint : SmartMoveMode.GuideWaypoint,
                            Confidence = confidence,
                            Reason = "Navigation path available.",
                            ChosenTarget = context
                        },
                        movementContext);
                    player.MoveToward(path[1]);
                    return;
                }
            }
            catch
            {
            }

            pathFailureCount++;
            ApplyConfidencePenalty(calibrationState, 1, "path build failed");

            if (player.Position.DistanceTo(target) <= directMoveDistance)
            {
                directFallbackCount++;
                ApplyConfidenceReward(calibrationState, 1, "direct fallback was allowed for nearby target");
                LogSmartMoveDecision(
                    new SmartMoveDecision
                    {
                        Mode = SmartMoveMode.DirectToLiveTarget,
                        Confidence = confidence,
                        Reason = "Path unavailable but target is close enough for direct move.",
                        ChosenTarget = context
                    },
                    movementContext);
                log($"[GuideMe] Path fallback: moving directly toward {context}");
                player.MoveToward(target);
                return;
            }

            if (!string.IsNullOrEmpty(step.TargetNpcName) &&
                pathFailureCount >= 4 &&
                stagnantMovementTicks >= 6 &&
                (step.QuestActions.Count > 0 || step.IsVendor || step.IsSetHome))
            {
                ApplyConfidencePenalty(calibrationState, 2, "repeated path failures during interaction movement");
                MarkWaypointAsProblematic(calibrationState, movementContext.RawGuideWaypoint, "repeated path failures during interaction movement");
                LogSmartMoveDecision(
                    new SmartMoveDecision
                    {
                        Mode = SmartMoveMode.RecoveryStop,
                        Confidence = confidence,
                        Reason = "Path repeatedly failed and distance is not shrinking; switching back to NPC search.",
                        ChosenTarget = step.TargetNpcName
                    },
                    movementContext);
                player.StopAllMovement();
                targetNpc = null;
                waitTicks = 0;
                phase = Phase.FindingNpc;
                return;
            }

            LogSmartMoveDecision(
                new SmartMoveDecision
                {
                    Mode = SmartMoveMode.GuideWaypoint,
                    Confidence = confidence,
                    Reason = "Using next waypoint fallback after path failure.",
                    ChosenTarget = context
                },
                movementContext);
            var nextWaypoint = Navigation.GetNextWaypoint(mapId, player.Position, target, false);
            player.MoveToward(nextWaypoint);
        }

        /// <summary>
        /// Check if a quest is currently in the player's quest log.
        /// Uses cached QuestRuntimeState.
        /// </summary>
        bool IsQuestInLog(int questId)
        {
            EnsureQuestStateCache();
            return cachedQuestState.IsQuestInLog(questId);
        }

        /// <summary>
        /// Check if a quest has been flagged as completed (ever turned in).
        /// Uses QuestStateReader for single-query check.
        /// </summary>
        static bool IsQuestFlaggedCompleted(int questId)
        {
            return QuestStateReader.IsQuestFlaggedCompleted(questId);
        }

        // ====================================================================
        // GRINDING OBJECTIVE PHASES
        // ====================================================================

        /// <summary>
        /// Main grinding loop: check objective progress, find a mob to kill.
        /// </summary>
        void UpdateGrindingObjective()
        {
            grindReturnPhase = Phase.GrindingObjective;

            if (TryHandleCompletedObjective())
                return;

            // Check if we got aggro — fight back immediately
            var aggressor = FindAggressor();
            if (aggressor != null)
            {
                grindTarget = aggressor;
                log($"[GuideMe] Aggro from {aggressor.Name}! Fighting back");
                phase = Phase.Fighting;
                fightTicks = 0;
                return;
            }

            // Periodically check if objective is done
            objectiveCheckCooldown++;
            if (objectiveCheckCooldown >= 10 || objectiveCheckCooldown == 1)
            {
                objectiveCheckCooldown = 0;
                LogObjectiveProgress();
                if (TryHandleCompletedObjective())
                    return;
            }

            if (TryStartVendorErrand())
                return;

            // Find a mob to attack
            grindTarget = FindGrindMob();

            if (grindTarget != null)
            {
                grindSearchTicks = 0;
                log($"[GuideMe] Target: {grindTarget.Name} ({player.Position.DistanceTo(grindTarget.Position):F0}y)");
                phase = Phase.MovingToGrindMob;
                return;
            }

            // No mob found — wander toward waypoints
            grindSearchTicks++;
            if (grindSearchTicks > GRIND_SEARCH_TIMEOUT && worldWaypoints.Count > 0)
            {
                // Cycle through waypoints to find mobs
                grindWaypointIndex = (grindWaypointIndex + 1) % worldWaypoints.Count;
                var wanderTarget = worldWaypoints[grindWaypointIndex];
                if (player.Position.DistanceTo(wanderTarget) > 10f)
                {
                    var nextWp = Navigation.GetNextWaypoint(mapId, player.Position, wanderTarget, false);
                    player.MoveToward(nextWp);
                }
                grindSearchTicks = 0;
            }
        }

        /// <summary>
        /// Navigate toward the target mob.
        /// </summary>
        void UpdateMovingToGrindMob()
        {
            if (!player.IsInCombat && TryHandleCompletedObjective())
                return;

            if (TryStartVendorErrand())
                return;

            // Check aggro from a different mob
            var aggressor = FindAggressor();
            if (aggressor != null && (grindTarget == null || aggressor.Guid != grindTarget.Guid))
            {
                grindTarget = aggressor;
                log($"[GuideMe] Aggro from {aggressor.Name}!");
            }

            // Target died or despawned
            if (grindTarget == null || grindTarget.Health <= 0)
            {
                phase = grindReturnPhase;
                grindSearchTicks = 0;
                return;
            }

            // Target was tapped by another player
            if (grindTarget.TappedByOther)
            {
                log($"[GuideMe] {grindTarget.Name} tapped by other player, re-targeting");
                grindTarget = null;
                phase = grindReturnPhase;
                return;
            }

            var dist = player.Position.DistanceTo(grindTarget.Position);

            // Close enough — start fighting
            if (dist < MELEE_RANGE)
            {
                player.StopAllMovement();
                phase = Phase.Fighting;
                fightTicks = 0;
                return;
            }

            // Player got into combat (pulled or body-pulled)
            if (player.IsInCombat)
            {
                phase = Phase.Fighting;
                fightTicks = 0;
                return;
            }

            CheckStuck();

            var nextWaypoint = Navigation.GetNextWaypoint(mapId, player.Position, grindTarget.Position, false);
            player.MoveToward(nextWaypoint);
        }

        /// <summary>
        /// Basic combat: face target, auto-attack, stay in range.
        /// Uses Lua CastSpellByName for class-appropriate abilities.
        /// </summary>
        void UpdateFighting()
        {
            fightTicks++;

            // Target is dead — go loot
            if (grindTarget == null || grindTarget.Health <= 0)
            {
                player.StopAllMovement();
                if (grindTarget != null && grindTarget.CanBeLooted)
                {
                    phase = Phase.LootingMob;
                    lootTicks = 0;
                    log($"[GuideMe] Target dead, looting");
                }
                else
                {
                    // No loot or target gone — check aggro, then back to grind
                    if (!player.IsInCombat && TryHandleCompletedObjective())
                        return;

                    if (TryStartVendorErrand())
                        return;

                    var nextAggressor = FindAggressor();
                    if (nextAggressor != null)
                    {
                        grindTarget = nextAggressor;
                        fightTicks = 0;
                        log($"[GuideMe] Chain combat: {nextAggressor.Name}");
                    }
                    else
                    {
                        phase = grindReturnPhase;
                        grindSearchTicks = 0;
                    }
                }
                return;
            }

            // Set target if not already targeted
            if (fightTicks == 1 || fightTicks % 20 == 0)
            {
                player.SetTarget(grindTarget.Guid);
            }

            var dist = player.Position.DistanceTo(grindTarget.Position);

            // Face the target
            player.Face(grindTarget.Position);

            // Move closer if too far
            if (dist > MELEE_RANGE + 1)
            {
                var nextWp = Navigation.GetNextWaypoint(mapId, player.Position, grindTarget.Position, false);
                player.MoveToward(nextWp);
            }
            else
            {
                player.StopAllMovement();
            }

            // Auto-attack
            if (fightTicks == 1 || fightTicks % 15 == 0)
            {
                Functions.LuaCall("if not IsCurrentAction(72) then AttackTarget() end");
            }

            // Cast basic damage ability every few ticks
            if (fightTicks == 3 || fightTicks % 25 == 0)
            {
                CastBasicNuke();
            }

            // Safety timeout: 60 seconds per mob
            if (fightTicks > 600)
            {
                log("[GuideMe] Fight timeout, moving on");
                grindTarget = null;
                phase = grindReturnPhase;
            }
        }

        /// <summary>
        /// Loot the dead mob's corpse.
        /// </summary>
        void UpdateLootingMob()
        {
            lootTicks++;

            if (grindTarget == null)
            {
                if (!player.IsInCombat && TryHandleCompletedObjective())
                    return;

                if (TryStartVendorErrand())
                    return;

                phase = grindReturnPhase;
                grindSearchTicks = 0;
                return;
            }

            var dist = player.Position.DistanceTo(grindTarget.Position);

            // Move to corpse
            if (dist >= LOOT_RANGE && lootTicks < 80)
            {
                var nextWp = Navigation.GetNextWaypoint(mapId, player.Position, grindTarget.Position, false);
                player.MoveToward(nextWp);
                return;
            }

            // Right-click to loot
            if (dist < LOOT_RANGE && (lootTicks == 1 || (lootTicks > 5 && lootTicks % 10 == 0)))
            {
                player.StopAllMovement();
                if (grindTarget.CanBeLooted)
                {
                    grindTarget.Interact();
                    // Auto-loot after short delay
                    if (lootTicks > 10)
                    {
                        Functions.LuaCall(@"
                            for i = GetNumLootItems(), 1, -1 do
                                LootSlot(i)
                            end");
                    }
                }
            }

            // Done looting (or can't loot anymore, or timeout)
            if (lootTicks > 25 || !grindTarget.CanBeLooted)
            {
                Functions.LuaCall("CloseLoot()");

                if (!player.IsInCombat && TryHandleCompletedObjective())
                    return;

                if (TryStartVendorErrand())
                    return;

                // Check for chain aggro
                var nextAggressor = FindAggressor();
                if (nextAggressor != null)
                {
                    grindTarget = nextAggressor;
                    phase = Phase.Fighting;
                    fightTicks = 0;
                    log($"[GuideMe] Chain combat after loot: {nextAggressor.Name}");
                }
                else
                {
                    phase = grindReturnPhase;
                    grindSearchTicks = 0;
                }
            }
        }

        bool TryHandleCompletedObjective()
        {
            if (!step.HasGrindObjective || !IsGrindObjectiveComplete())
                return false;

            if (!objectiveCompletionHandled)
            {
                objectiveCompletionHandled = true;
                log("[GuideMe] Objective complete! Returning to turn-in flow.");
            }

            player.StopAllMovement();
            grindTarget = null;
            fightTicks = 0;
            lootTicks = 0;
            grindSearchTicks = 0;

            var nonCompleteActions = step.QuestActions.Where(qa => qa.Action != "complete").ToList();
            if (nonCompleteActions.Count > 0 && !string.IsNullOrEmpty(step.TargetNpcName))
            {
                phase = Phase.FindingNpc;
                waitTicks = 0;
            }
            else
            {
                phase = Phase.Done;
            }

            return true;
        }

        void LogObjectiveProgress()
        {
            var progress = GetGrindObjectiveProgressSummary();
            if (string.IsNullOrEmpty(progress) || progress == lastObjectiveProgressLog)
                return;

            lastObjectiveProgressLog = progress;
            log($"[GuideMe] Objective progress: {progress}");
        }

        string GetGrindObjectiveProgressSummary()
        {
            var parts = new List<string>();

            foreach (var ca in step.QuestActions.Where(qa => qa.Action == "complete" && qa.ObjectiveIndex > 0))
            {
                var progress = GetQuestObjectiveProgress(ca.QuestId, ca.ObjectiveIndex);
                if (!string.IsNullOrEmpty(progress) && progress != "?")
                    parts.Add($"quest {ca.QuestId} obj {ca.ObjectiveIndex}: {progress}");
            }

            foreach (var ci in step.CollectItems)
            {
                if (ci.QuestId > 0 && ci.ObjectiveIndex > 0)
                {
                    var progress = GetQuestObjectiveProgress(ci.QuestId, ci.ObjectiveIndex);
                    if (!string.IsNullOrEmpty(progress) && progress != "?")
                        parts.Add($"quest {ci.QuestId} obj {ci.ObjectiveIndex}: {progress}");
                }
                else
                {
                    var count = GetItemCount(ci.ItemId);
                    parts.Add($"item {ci.ItemId}: {count}/{ci.Quantity}");
                }
            }

            if (step.IsQuestComplete)
                parts.Add($"quest {step.IsQuestCompleteId}: {(AreAllQuestObjectivesComplete(step.IsQuestCompleteId) ? "complete" : "incomplete")}");

            if (step.XpTarget != null)
                parts.Add(GetXpProgressSummary(step.XpTarget));

            return parts.Count > 0 ? string.Join(" | ", parts) : null;
        }

        // ====================================================================
        // GRINDING HELPERS
        // ====================================================================

        /// <summary>
        /// Find a valid mob to grind based on .mob names or any hostile if no names given.
        /// </summary>
        WoWUnit FindGrindMob()
        {
            var candidates = ObjectManager.Units
                .Where(u => u != null && u.Name != null && u.Position != null)
                .Where(u => u.Health > 0)
                .Where(u => !u.TappedByOther)
                .Where(u => !u.IsPet)
                .Where(u => u.UnitFlags != UnitFlags.UNIT_FLAG_NON_ATTACKABLE)
                .Where(u => u.Position.DistanceTo(player.Position) < MOB_SEARCH_DISTANCE);

            if (step.MobNames.Count > 0)
            {
                // Filter to only named mobs from .mob directives
                candidates = candidates.Where(u =>
                    step.MobNames.Any(m => u.Name.Equals(m, StringComparison.OrdinalIgnoreCase)));
            }
            else
            {
                // No specific mob names — target any hostile/unfriendly mob in level range
                candidates = candidates
                    .Where(u => u.UnitReaction == UnitReaction.Hostile || u.UnitReaction == UnitReaction.Unfriendly)
                    .Where(u => u.Level <= player.Level + 2 && u.Level >= player.Level - 5)
                    .Where(u => u.CreatureRank == CreatureRank.Normal);
            }

            return candidates
                .OrderBy(u => u.Position.DistanceTo(player.Position))
                .FirstOrDefault();
        }

        /// <summary>
        /// Find any mob that is currently attacking the player (aggressor).
        /// </summary>
        WoWUnit FindAggressor()
        {
            return ObjectManager.Units
                .Where(u => u != null && u.Health > 0)
                .Where(u => u.TargetGuid == player.Guid || (ObjectManager.Pet != null && u.TargetGuid == ObjectManager.Pet.Guid))
                .Where(u => u.IsInCombat)
                .OrderBy(u => u.Position.DistanceTo(player.Position))
                .FirstOrDefault();
        }

        /// <summary>
        /// Find any hostile mob in level range for level grinding (no specific mob name needed).
        /// </summary>
        WoWUnit FindLevelGrindMob()
        {
            return ObjectManager.Units
                .Where(u => u != null && u.Name != null && u.Position != null)
                .Where(u => u.Health > 0)
                .Where(u => !u.TappedByOther)
                .Where(u => !u.IsPet)
                .Where(u => u.UnitFlags != UnitFlags.UNIT_FLAG_NON_ATTACKABLE)
                .Where(u => u.Position.DistanceTo(player.Position) < MOB_SEARCH_DISTANCE)
                .Where(u => u.UnitReaction == UnitReaction.Hostile || u.UnitReaction == UnitReaction.Unfriendly)
                .Where(u => u.Level <= player.Level + 2 && u.Level >= player.Level - 5)
                .Where(u => u.CreatureRank == CreatureRank.Normal)
                .OrderBy(u => u.Position.DistanceTo(player.Position))
                .FirstOrDefault();
        }

        /// <summary>
        /// Get the player's current level using cached state.
        /// </summary>
        int GetPlayerLevel()
        {
            EnsureQuestStateCache();
            return cachedQuestState.Player.Level;
        }

        /// <summary>
        /// Check if Hearthstone (item 6948) is on cooldown.
        /// </summary>
        static bool IsHearthstoneOnCooldown()
        {
            try
            {
                var result = Functions.LuaCallWithResult(
                    "{0} = '0'; local s,d = GetItemCooldown(6948); if d and d > 0 then {0}='1' end");
                return result.Length > 0 && result[0] == "1";
            }
            catch { return true; } // Assume on CD if check fails
        }

        /// <summary>
        /// Check if the grind objective for this step is complete.
        /// Checks: quest objectives (.complete), XP target (.xp), collect items (.collect).
        /// </summary>
        bool IsGrindObjectiveComplete()
        {
            // Check .complete objectives
            var completeActions = step.QuestActions.Where(qa => qa.Action == "complete" && qa.ObjectiveIndex > 0).ToList();
            foreach (var ca in completeActions)
            {
                if (!IsQuestObjectiveComplete(ca.QuestId, ca.ObjectiveIndex))
                    return false;
            }

            // If the only indicator is .complete actions and we checked them all, they're done
            if (completeActions.Count > 0)
                return true;

            // Check .xp target
            if (step.XpTarget != null)
            {
                if (!IsXpTargetReached(step.XpTarget))
                    return false;
                return true;
            }

            // Check .collect items
            if (step.CollectItems.Count > 0)
            {
                foreach (var ci in step.CollectItems)
                {
                    if (ci.QuestId > 0 && ci.ObjectiveIndex > 0)
                    {
                        if (!IsQuestObjectiveComplete(ci.QuestId, ci.ObjectiveIndex))
                            return false;
                    }
                    else
                    {
                        // Check item count in inventory via Lua
                        if (!HasItemCount(ci.ItemId, ci.Quantity))
                            return false;
                    }
                }
                return true;
            }

            // Check .isQuestComplete
            if (step.IsQuestComplete)
            {
                return AreAllQuestObjectivesComplete(step.IsQuestCompleteId);
            }

            // If there are mob names but no progress indicator, we can't auto-determine completion
            // Return false to keep grinding; user can skip manually
            return false;
        }

        /// <summary>
        /// Ensures the cached QuestRuntimeState is fresh. Refreshes every 5 ticks (~500ms).
        /// </summary>
        void EnsureQuestStateCache()
        {
            questStateCacheTick++;
            if (cachedQuestState == null || questStateCacheTick >= 5)
            {
                cachedQuestState = QuestStateReader.CaptureState();
                questStateCacheTick = 0;
            }
        }

        /// <summary>
        /// Force refresh the cached quest state (call after quest accept/turnin).
        /// </summary>
        void InvalidateQuestStateCache()
        {
            cachedQuestState = null;
            questStateCacheTick = 99;
        }

        /// <summary>
        /// Check if a specific quest objective (1-based index) is complete.
        /// Uses cached QuestRuntimeState instead of individual Lua calls.
        /// </summary>
        bool IsQuestObjectiveComplete(int questId, int objectiveIndex)
        {
            EnsureQuestStateCache();
            return cachedQuestState.IsObjectiveComplete(questId, objectiveIndex);
        }

        /// <summary>
        /// Get the progress string for a quest objective, e.g. "3/10".
        /// Uses cached QuestRuntimeState.
        /// </summary>
        string GetQuestObjectiveProgress(int questId, int objectiveIndex)
        {
            EnsureQuestStateCache();
            var quest = cachedQuestState.GetActiveQuest(questId);
            if (quest == null)
                return cachedQuestState.IsQuestCompleted(questId) ? "complete" : "?";
            if (quest.CompletionState == QuestCompletionState.Complete)
                return "complete";
            foreach (var obj in quest.Objectives)
            {
                if (obj.Index == objectiveIndex)
                {
                    if (obj.IsDone) return "done";
                    if (obj.CurrentProgress.HasValue && obj.RequiredProgress.HasValue)
                        return $"{obj.CurrentProgress}/{obj.RequiredProgress}";
                    return "pending";
                }
            }
            return "?";
        }

        /// <summary>
        /// Check if all objectives for a quest are complete.
        /// Uses cached QuestRuntimeState.
        /// </summary>
        bool AreAllQuestObjectivesComplete(int questId)
        {
            EnsureQuestStateCache();
            return cachedQuestState.AreAllObjectivesComplete(questId);
        }

        /// <summary>
        /// Check if player has at least 'count' of an item by item ID.
        /// </summary>
        static bool HasItemCount(int itemId, int count)
        {
            try
            {
                var cur = GetItemCount(itemId);
                if (cur >= 0)
                    return cur >= count;
                return false;
            }
            catch { return false; }
        }

        static int GetItemCount(int itemId)
        {
            return QuestStateReader.GetItemCount(itemId);
        }

        /// <summary>
        /// Check if XP target from .xp directive is reached.
        /// Uses cached QuestRuntimeState.
        /// </summary>
        bool IsXpTargetReached(GuideXpTarget target)
        {
            EnsureQuestStateCache();
            var p = cachedQuestState.Player;

            if (target.IsBelow)
                return p.Level < target.Level;

            if (target.XpOffset > 0)
                return p.Level > target.Level || (p.Level == target.Level && p.Xp >= target.XpOffset);

            if (target.XpFromLevel > 0)
                return p.Level >= target.Level || (p.Level == target.Level - 1 && (p.XpMax - p.Xp) <= target.XpFromLevel);

            return p.Level >= target.Level;
        }

        /// <summary>
        /// Get XP progress summary using cached state.
        /// </summary>
        string GetXpProgressSummary(GuideXpTarget target)
        {
            EnsureQuestStateCache();
            var p = cachedQuestState.Player;

            if (target.XpOffset > 0)
                return $"xp: level {p.Level}, {p.Xp}/{p.XpMax}, target L{target.Level}+{target.XpOffset}";
            if (target.XpFromLevel > 0)
                return $"xp: level {p.Level}, {p.Xp}/{p.XpMax}, target within {target.XpFromLevel} of L{target.Level}";
            if (target.IsBelow)
                return $"xp: level {p.Level}, target below {target.Level}";
            return $"xp: level {p.Level}, target {target.Level}";
        }

        /// <summary>
        /// Cast a basic damage ability based on player class.
        /// Falls back to auto-attack if no castable ability is known.
        /// </summary>
        void CastBasicNuke()
        {
            // Use a generic Lua approach: try common damage abilities
            Functions.LuaCall(@"
                local _,cls = UnitClass('player')
                if cls == 'SHAMAN' then
                    if GetSpellCooldown('Lightning Bolt') == 0 then CastSpellByName('Lightning Bolt') end
                elseif cls == 'MAGE' then
                    if GetSpellCooldown('Frostbolt') == 0 then CastSpellByName('Frostbolt') end
                elseif cls == 'PRIEST' then
                    if GetSpellCooldown('Smite') == 0 then CastSpellByName('Smite') end
                elseif cls == 'WARLOCK' then
                    if GetSpellCooldown('Shadow Bolt') == 0 then CastSpellByName('Shadow Bolt') end
                elseif cls == 'DRUID' then
                    if GetSpellCooldown('Wrath') == 0 then CastSpellByName('Wrath') end
                elseif cls == 'HUNTER' then
                    if GetSpellCooldown('Auto Shot') == 0 then CastSpellByName('Auto Shot') end
                elseif cls == 'PALADIN' then
                    if GetSpellCooldown('Judgement') == 0 then CastSpellByName('Judgement') end
                end
            ");
        }
    }
}
