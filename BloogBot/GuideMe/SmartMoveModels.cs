using BloogBot.Game;
using System;
using System.Collections.Generic;

namespace BloogBot.GuideMe
{
    public enum SmartMoveMode
    {
        None,
        NpcSearch,
        ObjectiveSearch,
        GuideWaypoint,
        TransformedWaypoint,
        DirectToLiveTarget,
        RecoveryStop
    }

    public enum SmartMoveConfidence
    {
        None,
        Low,
        Medium,
        High
    }

    public enum CalibrationAnchorSource
    {
        Player,
        Npc,
        GuideConfirmed
    }

    public sealed class GuideLuaSnapshot
    {
        public string ZoneText { get; set; }
        public string SubZoneText { get; set; }
        public int MapAreaId { get; set; }
        public float PlayerMapX { get; set; }
        public float PlayerMapY { get; set; }
        public bool HasTarget { get; set; }
        public string TargetName { get; set; }
        public bool TargetDead { get; set; }
        public bool TargetFriendly { get; set; }
        public bool MerchantOpen { get; set; }
        public bool GossipOpen { get; set; }
    }

    public sealed class ZoneCalibrationAnchor
    {
        public float MapX { get; set; }
        public float MapY { get; set; }
        public float WorldX { get; set; }
        public float WorldY { get; set; }
        public CalibrationAnchorSource Source { get; set; }
        public DateTime RecordedAtUtc { get; set; }
    }

    public sealed class ZoneCalibrationState
    {
        public string ZoneKey { get; set; }
        public List<ZoneCalibrationAnchor> Anchors { get; } = new List<ZoneCalibrationAnchor>();
        public SmartMoveConfidence Confidence { get; set; }
        public float? OffsetX { get; set; }
        public float? OffsetY { get; set; }
        public float ResidualError { get; set; }
        public int ConfidencePenalty { get; set; }
        public string LastConfidenceReason { get; set; }
        public float? LastReliableOffsetX { get; set; }
        public float? LastReliableOffsetY { get; set; }
        public int SuccessfulCalibrationCount { get; set; }
        public Dictionary<string, int> BadWaypointCounts { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class GuideMovementContext
    {
        public int StepIndex { get; set; }
        public string StepKind { get; set; }
        public string TargetName { get; set; }
        public GuideWaypoint RawGuideWaypoint { get; set; }
        public Position CurrentWorldTarget { get; set; }
        public float CurrentDistance { get; set; }
        public float? LastDistance { get; set; }
        public string DistanceTrend { get; set; }
        public int PathFailCount { get; set; }
        public int DirectFallbackCount { get; set; }
    }

    public sealed class SmartMoveDecision
    {
        public SmartMoveMode Mode { get; set; }
        public SmartMoveConfidence Confidence { get; set; }
        public string Reason { get; set; }
        public string ChosenTarget { get; set; }
    }
}
