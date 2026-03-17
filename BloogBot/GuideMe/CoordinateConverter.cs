using BloogBot.Game;
using System.Collections.Generic;

namespace BloogBot.GuideMe
{
    /// <summary>
    /// Converts RestedXP map-percentage coordinates to WoW world coordinates.
    /// Uses WoW 3.3.5 WorldMapArea DBC data (static, zero runtime cost).
    /// 
    /// WoW coordinate system:
    ///   X axis = North(+) / South(-)
    ///   Y axis = West(+) / East(-)
    ///   Z axis = Up(+) / Down(-)
    /// 
    /// Map percentage system (RestedXP / GetPlayerMapPosition):
    ///   mapX = 0 (left/west) to 1 (right/east)  → maps to world Y axis (inverted)
    ///   mapY = 0 (top/north) to 1 (bottom/south) → maps to world X axis (inverted)
    /// 
    /// Conversion formula:
    ///   worldX = locTop   - (mapPctY * (locTop - locBottom))
    ///   worldY = locLeft  - (mapPctX * (locLeft - locRight))
    /// </summary>
    public static class CoordinateConverter
    {
        struct ZoneBounds
        {
            public readonly float LocLeft;   // max Y (west)
            public readonly float LocRight;  // min Y (east)
            public readonly float LocTop;    // max X (north)
            public readonly float LocBottom; // min X (south)

            public ZoneBounds(float locLeft, float locRight, float locTop, float locBottom)
            {
                LocLeft = locLeft;
                LocRight = locRight;
                LocTop = locTop;
                LocBottom = locBottom;
            }
        }

        struct ZoneOffset
        {
            public readonly float OffsetX;
            public readonly float OffsetY;

            public ZoneOffset(float offsetX, float offsetY)
            {
                OffsetX = offsetX;
                OffsetY = offsetY;
            }
        }

        // WoW 3.3.5 WorldMapArea DBC entries
        // Key = zone name (lowercase), Value = (locLeft, locRight, locTop, locBottom)
        static readonly Dictionary<string, ZoneBounds> ZoneData = new Dictionary<string, ZoneBounds>
        {
            // === Kalimdor (MapID 1) ===
            ["durotar"] = new ZoneBounds(1581.25f, -1116.67f, -3641.67f, -5443.75f),
            ["orgrimmar"] = new ZoneBounds(2029.17f, 681.25f, -4127.08f, -5029.17f),
            ["mulgore"] = new ZoneBounds(133.33f, -2564.58f, -158.33f, -1960.42f),
            ["thunderbluff"] = new ZoneBounds(-258.33f, -933.33f, -570.83f, -1021.88f),
            ["thebarrens"] = new ZoneBounds(1881.25f, -2414.58f, -1843.75f, -5710.42f),
            ["teldrassil"] = new ZoneBounds(11133.33f, 8435.42f, 966.67f, -835.42f),
            ["darkshore"] = new ZoneBounds(8043.75f, 5345.83f, 533.33f, -1268.75f),
            ["ashenvale"] = new ZoneBounds(5464.58f, 2766.67f, -218.75f, -2020.83f),
            ["stonetalon"] = new ZoneBounds(2997.92f, 300.00f, -75.00f, -1877.08f),
            ["thousandneedles"] = new ZoneBounds(-3266.67f, -5964.58f, -1577.08f, -3379.17f),
            ["desolace"] = new ZoneBounds(3495.83f, 797.92f, 797.92f, -1004.17f),
            ["dustwallow"] = new ZoneBounds(283.33f, -2414.58f, -2520.83f, -4322.92f),
            ["feralas"] = new ZoneBounds(1647.92f, -1050.00f, -1652.08f, -3454.17f),
            ["tanaris"] = new ZoneBounds(-2662.50f, -5360.42f, -3879.17f, -5681.25f),
            ["azshara"] = new ZoneBounds(6262.50f, 3564.58f, 2287.50f, 485.42f),
            ["felwood"] = new ZoneBounds(6262.50f, 3564.58f, 3622.92f, 1820.83f),
            ["ungorocrater"] = new ZoneBounds(-3564.58f, -6262.50f, -3579.17f, -5381.25f),
            ["silithus"] = new ZoneBounds(-3564.58f, -6262.50f, -5412.50f, -7214.58f),
            ["winterspring"] = new ZoneBounds(8043.75f, 5345.83f, 4666.67f, 2864.58f),
            ["moonglade"] = new ZoneBounds(8247.92f, 6897.92f, 3016.67f, 2116.67f),

            // === Eastern Kingdoms (MapID 0) ===
            ["elwynnforest"] = new ZoneBounds(358.33f, -2339.58f, -9018.75f, -10820.83f),
            ["dunmorogh"] = new ZoneBounds(883.33f, -1814.58f, -4645.83f, -6447.92f),
            ["tirisfalglades"] = new ZoneBounds(3647.92f, 950.00f, 1539.58f, -262.50f),
            ["tirisfal"] = new ZoneBounds(3647.92f, 950.00f, 1539.58f, -262.50f),
            ["undercity"] = new ZoneBounds(2175.00f, 1325.00f, 275.00f, -293.75f),
            ["silverpine"] = new ZoneBounds(2247.92f, -450.00f, 675.00f, -1127.08f),
            ["eversongwoods"] = new ZoneBounds(10425.00f, 7727.08f, -6427.08f, -8229.17f),
            ["silvermoon"] = new ZoneBounds(10075.00f, 9400.00f, -6675.00f, -7126.04f),
            ["silvermooncity"] = new ZoneBounds(10075.00f, 9400.00f, -6675.00f, -7126.04f),
            ["lochmodan"] = new ZoneBounds(-2112.50f, -4810.42f, -3283.33f, -5085.42f),
            ["westfall"] = new ZoneBounds(625.00f, -2072.92f, -9881.25f, -11683.33f),
            ["redridgemountains"] = new ZoneBounds(-225.00f, -2922.92f, -8745.83f, -10547.92f),
            ["duskwood"] = new ZoneBounds(458.33f, -2239.58f, -10118.75f, -11920.83f),
            ["hillsbrad"] = new ZoneBounds(1025.00f, -1672.92f, -143.75f, -1945.83f),
            ["alteracmountains"] = new ZoneBounds(1700.00f, -997.92f, 372.92f, -1429.17f),
            ["arathihighlands"] = new ZoneBounds(625.00f, -2072.92f, -1052.08f, -2854.17f),
            ["wetlands"] = new ZoneBounds(-1050.00f, -3747.92f, -2656.25f, -4458.33f),
            ["stranglethorn"] = new ZoneBounds(1025.00f, -1672.92f, -11568.75f, -13370.83f),
            ["swampofsorrows"] = new ZoneBounds(-1312.50f, -4010.42f, -10120.83f, -11922.92f),
            ["blasted"] = new ZoneBounds(-1312.50f, -4010.42f, -11179.17f, -12981.25f),
            ["burningstepp"] = new ZoneBounds(-687.50f, -3385.42f, -7618.75f, -9420.83f),
            ["searinggorge"] = new ZoneBounds(-687.50f, -3385.42f, -6412.50f, -8214.58f),
            ["hinterlands"] = new ZoneBounds(1462.50f, -1235.42f, -2029.17f, -3831.25f),
            ["plaguelands"] = new ZoneBounds(3918.75f, 1220.83f, 1572.92f, -229.17f),
            ["easternplaguelands"] = new ZoneBounds(3918.75f, 1220.83f, 2668.75f, 866.67f),

            // === Outland (MapID 530) ===
            ["hellfire"] = new ZoneBounds(6700.00f, 4002.08f, 560.42f, -1241.67f),
            ["zangarmarsh"] = new ZoneBounds(7831.25f, 5133.33f, 610.42f, -1191.67f),
            ["nagrand"] = new ZoneBounds(6831.25f, 4133.33f, -2070.83f, -3872.92f),
            ["terokkar"] = new ZoneBounds(5072.92f, 2375.00f, -1800.00f, -3602.08f),
            ["bladesedge"] = new ZoneBounds(8337.50f, 5639.58f, 2835.42f, 1033.33f),
            ["netherstorm"] = new ZoneBounds(7062.50f, 4364.58f, 4487.50f, 2685.42f),
            ["shadowmoon"] = new ZoneBounds(4375.00f, 1677.08f, -2670.83f, -4472.92f),

            // === Northrend (MapID 571) ===
            ["borean"] = new ZoneBounds(7462.50f, 4764.58f, 2941.67f, 1139.58f),
            ["howlingfjord"] = new ZoneBounds(2922.92f, 225.00f, 62.50f, -1739.58f),
            ["dragonblight"] = new ZoneBounds(5550.00f, 2852.08f, 1012.50f, -789.58f),
            ["grizzlyhills"] = new ZoneBounds(5618.75f, 2920.83f, -1235.42f, -3037.50f),
            ["zuldrak"] = new ZoneBounds(6518.75f, 3820.83f, -1118.75f, -2920.83f),
            ["sholazar"] = new ZoneBounds(7750.00f, 5052.08f, -1254.17f, -3056.25f),
            ["stormpeaks"] = new ZoneBounds(9375.00f, 6677.08f, 562.50f, -1239.58f),
            ["icecrown"] = new ZoneBounds(8491.67f, 5793.75f, 2941.67f, 1139.58f),
        };

        static readonly Dictionary<string, ZoneOffset> ZoneOffsets = new Dictionary<string, ZoneOffset>();

        // MapID lookup by zone name
        static readonly Dictionary<string, uint> ZoneMapIds = new Dictionary<string, uint>
        {
            // Kalimdor = 1
            ["durotar"] = 1,
            ["orgrimmar"] = 1,
            ["mulgore"] = 1,
            ["thunderbluff"] = 1,
            ["thebarrens"] = 1,
            ["teldrassil"] = 1,
            ["darkshore"] = 1,
            ["ashenvale"] = 1,
            ["stonetalon"] = 1,
            ["thousandneedles"] = 1,
            ["desolace"] = 1,
            ["dustwallow"] = 1,
            ["feralas"] = 1,
            ["tanaris"] = 1,
            ["azshara"] = 1,
            ["felwood"] = 1,
            ["ungorocrater"] = 1,
            ["silithus"] = 1,
            ["winterspring"] = 1,
            ["moonglade"] = 1,

            // Eastern Kingdoms = 0
            ["elwynnforest"] = 0,
            ["dunmorogh"] = 0,
            ["tirisfalglades"] = 0,
            ["tirisfal"] = 0,
            ["undercity"] = 0,
            ["silverpine"] = 0,
            ["eversongwoods"] = 0,
            ["silvermoon"] = 0,
            ["silvermooncity"] = 0,
            ["lochmodan"] = 0,
            ["westfall"] = 0,
            ["redridgemountains"] = 0,
            ["duskwood"] = 0,
            ["hillsbrad"] = 0,
            ["alteracmountains"] = 0,
            ["arathihighlands"] = 0,
            ["wetlands"] = 0,
            ["stranglethorn"] = 0,
            ["swampofsorrows"] = 0,
            ["blasted"] = 0,
            ["burningstepp"] = 0,
            ["searinggorge"] = 0,
            ["hinterlands"] = 0,
            ["plaguelands"] = 0,
            ["easternplaguelands"] = 0,

            // Outland = 530
            ["hellfire"] = 530,
            ["zangarmarsh"] = 530,
            ["nagrand"] = 530,
            ["terokkar"] = 530,
            ["bladesedge"] = 530,
            ["netherstorm"] = 530,
            ["shadowmoon"] = 530,

            // Northrend = 571
            ["borean"] = 571,
            ["howlingfjord"] = 571,
            ["dragonblight"] = 571,
            ["grizzlyhills"] = 571,
            ["zuldrak"] = 571,
            ["sholazar"] = 571,
            ["stormpeaks"] = 571,
            ["icecrown"] = 571,
        };

        /// <summary>
        /// Convert RestedXP map-percentage coordinates to WoW world Position.
        /// Z is estimated from player's current Z. Navigation/mmaps will correct it.
        /// </summary>
        public static Position MapPercentToWorld(string zoneName, float mapPctX, float mapPctY, float estimatedZ = 0)
        {
            var key = NormalizeZoneName(zoneName);

            if (!ZoneData.ContainsKey(key))
                return null;

            var bounds = ZoneData[key];

            if (ZoneOffsets.TryGetValue(key, out var offset))
                return Convert(bounds, mapPctX, mapPctY, estimatedZ, offset);

            return Convert(bounds, mapPctX, mapPctY, estimatedZ, null);
        }

        public static Position MapPercentToWorld(string zoneName, float mapPctX, float mapPctY, float estimatedZ, float? offsetX, float? offsetY)
        {
            var key = NormalizeZoneName(zoneName);

            if (!ZoneData.ContainsKey(key))
                return null;

            var bounds = ZoneData[key];
            if (offsetX.HasValue && offsetY.HasValue)
                return Convert(bounds, mapPctX, mapPctY, estimatedZ, new ZoneOffset(offsetX.Value, offsetY.Value));

            return Convert(bounds, mapPctX, mapPctY, estimatedZ, null);
        }

        public static bool TryCalibrateZoneOffset(string zoneName, float mapPctX, float mapPctY, Position actualWorldPosition, out Position offset)
        {
            offset = null;

            var key = NormalizeZoneName(zoneName);
            if (!ZoneData.ContainsKey(key) || actualWorldPosition == null)
                return false;

            var expected = Convert(ZoneData[key], mapPctX, mapPctY, actualWorldPosition.Z, null);
            var zoneOffset = new ZoneOffset(
                actualWorldPosition.X - expected.X,
                actualWorldPosition.Y - expected.Y);

            if (ZoneOffsets.TryGetValue(key, out var existing) &&
                System.Math.Abs(existing.OffsetX - zoneOffset.OffsetX) < 0.5f &&
                System.Math.Abs(existing.OffsetY - zoneOffset.OffsetY) < 0.5f)
            {
                return false;
            }

            ZoneOffsets[key] = zoneOffset;
            offset = new Position(zoneOffset.OffsetX, zoneOffset.OffsetY, 0);
            return true;
        }

        static Position Convert(ZoneBounds bounds, float mapPctX, float mapPctY, float estimatedZ, ZoneOffset? offset)
        {
            // RestedXP gives percentages as 0-100, convert to 0-1
            var pctX = mapPctX / 100f;
            var pctY = mapPctY / 100f;

            // WoW's X/Y is swapped relative to map display
            var worldX = bounds.LocTop - (pctY * (bounds.LocTop - bounds.LocBottom));
            var worldY = bounds.LocLeft - (pctX * (bounds.LocLeft - bounds.LocRight));

            if (offset.HasValue)
            {
                worldX += offset.Value.OffsetX;
                worldY += offset.Value.OffsetY;
            }

            return new Position(worldX, worldY, estimatedZ);
        }

        /// <summary>
        /// Get the MapID for a zone name (needed for Navigation pathfinding).
        /// </summary>
        public static uint? GetMapId(string zoneName)
        {
            var key = NormalizeZoneName(zoneName);
            if (ZoneMapIds.ContainsKey(key))
                return ZoneMapIds[key];
            return null;
        }

        public static bool IsZoneKnown(string zoneName)
        {
            return ZoneData.ContainsKey(NormalizeZoneName(zoneName));
        }

        static string NormalizeZoneName(string zoneName)
        {
            return zoneName.ToLowerInvariant()
                .Replace(" ", "")
                .Replace("'", "")
                .Replace("-", "")
                .Replace("the ", "");
        }
    }
}
