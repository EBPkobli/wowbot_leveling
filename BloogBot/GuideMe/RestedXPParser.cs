using BloogBot.Game.Enums;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace BloogBot.GuideMe
{
    // A single waypoint from .goto Zone,X,Y[,dist[,delay]]
    public class GuideWaypoint
    {
        public string Zone { get; set; }
        public float MapX { get; set; }
        public float MapY { get; set; }
        public float Dist { get; set; } = 0; // reach distance (0 = use default)
        public float Delay { get; set; } = 0; // 0 means stop here
        public int QuestId { get; set; }
        public int ObjectiveIndex { get; set; }
        public int ObjectiveMax { get; set; }

        public override string ToString() => $"{Zone}({MapX},{MapY})";
    }

    // A quest action from .accept / .turnin / .complete
    public class GuideQuestAction
    {
        public string Action { get; set; } // "accept", "turnin", "complete"
        public int QuestId { get; set; }
        public int ObjectiveIndex { get; set; } // 1-based objective index for .complete
        public string Description { get; set; }
        public bool SkipIfMissing { get; set; }
        public bool SkipIfIncomplete { get; set; }
        public int RequiredTurnInQuestId { get; set; }
    }

    // A collect requirement from .collect ItemID,Qty[,QuestID,ObjIdx]
    public class GuideCollectItem
    {
        public int ItemId { get; set; }
        public int Quantity { get; set; }
        public int QuestId { get; set; }      // 0 if not quest-linked
        public int ObjectiveIndex { get; set; } // 0 if not quest-linked
        public string Description { get; set; }
    }

    // XP target from .xp directives
    public class GuideXpTarget
    {
        public int Level { get; set; }
        public int XpOffset { get; set; }      // +XP above level, or 0
        public int XpFromLevel { get; set; }    // -XP remaining to level, or 0
        public bool IsBelow { get; set; }       // <Level = must be below
    }

    public class GuideMoneyRequirement
    {
        public bool IsGreaterThan { get; set; }
        public int CopperAmount { get; set; }
    }

    public class GuideItemCountRequirement
    {
        public List<int> ItemIds { get; set; } = new List<int>();
        public int Quantity { get; set; }
        public int Operator { get; set; } // -1: <, 0: >=, 1: >
        public bool IsEqual { get; set; }
        public bool IncludeBank { get; set; }
    }

    public class GuideXpRateRequirement
    {
        public double? MinInclusive { get; set; }
        public double? MaxInclusive { get; set; }

        public bool Matches(double xpRate)
        {
            if (MinInclusive.HasValue && xpRate < MinInclusive.Value)
                return false;

            if (MaxInclusive.HasValue && xpRate > MaxInclusive.Value)
                return false;

            return true;
        }
    }

    // One parsed "step" block from a RestedXP guide
    public class GuideStep
    {
        public int StepIndex { get; set; }
        public List<GuideWaypoint> Waypoints { get; set; } = new List<GuideWaypoint>();
        public List<GuideQuestAction> QuestActions { get; set; } = new List<GuideQuestAction>();
        public string TargetNpcName { get; set; }
        public string Description { get; set; }
        public bool CompletewithNext { get; set; }
        public string CompletewithValue { get; set; }  // "next", label name, or NPC name
        public string Label { get; set; }
        public bool IsLoop { get; set; }
        public bool IsSticky { get; set; }
        public bool IsOptional { get; set; }
        public string RequiresLabel { get; set; }
        public string FlyDestination { get; set; }  // .fly taxi destination
        public bool IsSetHome { get; set; }          // .home
        public string TrainAction { get; set; }      // .train
        public bool IsVendor { get; set; }           // .vendor — sell trash to NPC
        public bool UseHearthstone { get; set; }       // .hs — use hearthstone
        public int UseItemId { get; set; }              // .use ItemId
        public int RequiredLevel { get; set; }          // #level N — step requires this level
        public List<string> MobNames { get; set; } = new List<string>(); // .mob targets
        public List<GuideCollectItem> CollectItems { get; set; } = new List<GuideCollectItem>(); // .collect
        public GuideXpTarget XpTarget { get; set; }    // .xp grind target
        public bool IsQuestComplete { get; set; }       // .isQuestComplete check
        public int IsQuestCompleteId { get; set; }      // quest ID for .isQuestComplete
        public List<int> IsQuestAvailableIds { get; set; } = new List<int>(); // .isQuestAvailable
        public List<int> IsOnQuestIds { get; set; } = new List<int>(); // .isOnQuest
        public List<int> IsQuestTurnedInIds { get; set; } = new List<int>(); // .isQuestTurnedIn
        public List<GuideMoneyRequirement> MoneyRequirements { get; set; } = new List<GuideMoneyRequirement>(); // .money
        public List<GuideItemCountRequirement> ItemCountRequirements { get; set; } = new List<GuideItemCountRequirement>(); // .itemcount
        public GuideXpRateRequirement XpRateRequirement { get; set; } // #xprate
        public List<int> SkipGossipOptions { get; set; } = new List<int>(); // .skipgossip

        /// <summary>
        /// Machine-readable conditions for score-based resume matching.
        /// Built after parsing by StepMatchConditionsBuilder.
        /// </summary>
        public StepMatchConditions MatchConditions { get; set; }

        /// <summary>
        /// True if this step has grinding objectives (mobs to kill, items to collect, or XP target).
        /// </summary>
        public bool HasGrindObjective =>
            MobNames.Count > 0 ||
            QuestActions.Any(qa => qa.Action == "complete" && qa.ObjectiveIndex > 0) ||
            CollectItems.Count > 0 ||
            XpTarget != null;

        // For compatibility with old single-step usage
        public string Zone => Waypoints.Count > 0 ? Waypoints[0].Zone : null;
        public float MapX => Waypoints.Count > 0 ? Waypoints[0].MapX : 0;
        public float MapY => Waypoints.Count > 0 ? Waypoints[0].MapY : 0;
        public int QuestId => QuestActions.Count > 0 ? QuestActions[0].QuestId : 0;
        public string QuestAction => QuestActions.Count > 0 ? QuestActions[0].Action : null;

        public override string ToString()
        {
            var parts = new List<string>();
            if (Waypoints.Count > 0)
                parts.Add($"goto {Zone}({MapX},{MapY})" + (Waypoints.Count > 1 ? $" +{Waypoints.Count - 1} wp" : ""));
            foreach (var qa in QuestActions)
                parts.Add($"{qa.Action} {qa.QuestId}");
            if (!string.IsNullOrEmpty(TargetNpcName))
                parts.Add($"target {TargetNpcName}");
            if (!string.IsNullOrEmpty(Description))
                parts.Add(Description.Length > 50 ? Description.Substring(0, 50) + "..." : Description);
            return parts.Count > 0 ? string.Join(" | ", parts) : "(empty step)";
        }
    }

    // Parsed guide header + list of steps
    public class ParsedGuide
    {
        public string Name { get; set; }
        public string Group { get; set; }
        public string Next { get; set; }
        public string DefaultFor { get; set; }    // #defaultfor race/class
        public bool IsClassic { get; set; }
        public bool IsTbc { get; set; }
        public bool IsWotlk { get; set; }
        public int Season { get; set; } = -1;      // #season value, -1 = not set
        public List<GuideStep> Steps { get; set; } = new List<GuideStep>();
    }

    public static class RestedXPParser
    {
        /// <summary>
        /// Parse the full RestedXP guide Lua text.
        /// Extracts all RegisterGuide blocks, filters for WotLK Horde,
        /// and returns a list of ParsedGuide.
        /// </summary>
        public static List<ParsedGuide> ParseGuides(string luaText, string playerClass = null, string playerRace = null, double xpRate = 1.0)
        {
            var guides = new List<ParsedGuide>();

            // Extract all guide blocks between [[ and ]]
            var blockPattern = new Regex(@"RegisterGuide\s*\(\s*\[\[(.*?)\]\]", RegexOptions.Singleline);
            var matches = blockPattern.Matches(luaText);

            foreach (Match match in matches)
            {
                var blockText = match.Groups[1].Value;
                var guide = ParseSingleGuide(blockText, playerClass, playerRace, xpRate);
                if (guide == null)
                    continue;

                // Skip SoD-only guides (season 2)
                if (guide.Season == 2)
                    continue;

                // Skip guides whose #defaultfor doesn't match player race/class
                if (!string.IsNullOrEmpty(guide.DefaultFor) &&
                    !string.IsNullOrEmpty(playerRace))
                {
                    if (!EvaluateConditionalExpression(guide.DefaultFor, playerClass, playerRace))
                        continue;
                }

                guides.Add(guide);
            }

            return guides;
        }

        /// <summary>
        /// Parse a single guide block (content between [[ and ]]).
        /// </summary>
        public static ParsedGuide ParseSingleGuide(string guideText, string playerClass = null, string playerRace = null, double xpRate = 1.0)
        {
            var guide = new ParsedGuide();
            var lines = guideText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            // First pass: collect header lines and split into step blocks
            var stepBlocks = new List<List<string>>();
            List<string> currentBlock = null;
            bool isHorde = false;

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("--"))
                    continue;

                // Header-level tags (before/outside steps)
                if (line.StartsWith("#") && currentBlock == null)
                {
                    ParseHeaderDirective(line, guide, ref isHorde);
                    continue;
                }

                if (line == "<< Horde")
                {
                    isHorde = true;
                    continue;
                }

                // "step" keyword starts a new block
                if (line == "step" || line.StartsWith("step ") || line.StartsWith("step\t"))
                {
                    // Check if step line itself has a conditional: "step << Warrior/Shaman tbc"
                    var stepConditional = ExtractConditional(line, "step");
                    currentBlock = new List<string>();
                    if (stepConditional != null)
                        currentBlock.Add("__STEP_COND__:" + stepConditional);
                    stepBlocks.Add(currentBlock);
                    continue;
                }

                if (currentBlock != null)
                    currentBlock.Add(line);
            }

            // Parse each step block
            int stepIdx = 0;
            foreach (var block in stepBlocks)
            {
                var step = ParseStepBlock(block, playerClass, playerRace, xpRate);
                if (step != null)
                {
                    step.StepIndex = stepIdx++;
                    guide.Steps.Add(step);
                }
            }

            return guide;
        }

        /// <summary>
        /// Parse a single step block (from "step" to next "step").
        /// Returns null if the step should be skipped for the current class/version.
        /// </summary>
        static GuideStep ParseStepBlock(List<string> lines, string playerClass, string playerRace, double xpRate)
        {
            var step = new GuideStep();
            string stepConditional = null;

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("--"))
                    continue;

                // Internal marker for step-level conditional
                if (line.StartsWith("__STEP_COND__:"))
                {
                    stepConditional = line.Substring("__STEP_COND__:".Length);
                    continue;
                }

                // Check line-level conditional << tag
                if (!PassesConditionalFilter(line, playerClass, playerRace))
                    continue;

                // Strip the conditional tag for parsing
                var cleanLine = StripConditionalTag(line);

                // Step-level directives
                if (cleanLine.StartsWith("#"))
                {
                    ParseStepDirective(cleanLine, step);
                    continue;
                }

                // .goto Zone,X,Y[,dist[,delay]]
                if (cleanLine.StartsWith(".goto ", StringComparison.OrdinalIgnoreCase))
                {
                    var wp = ParseGotoLine(cleanLine);
                    if (wp != null)
                        step.Waypoints.Add(wp);
                }
                else if (cleanLine.StartsWith(".questgoto ", StringComparison.OrdinalIgnoreCase))
                {
                    var wp = ParseQuestGotoLine(cleanLine);
                    if (wp != null)
                        step.Waypoints.Add(wp);
                }
                // .accept QuestID >>Description
                else if (cleanLine.StartsWith(".accept ", StringComparison.OrdinalIgnoreCase))
                {
                    var qa = ParseQuestActionLine(cleanLine, ".accept ", "accept");
                    if (qa != null)
                        step.QuestActions.Add(qa);
                }
                // .turnin QuestID >>Description
                else if (cleanLine.StartsWith(".turnin ", StringComparison.OrdinalIgnoreCase))
                {
                    var qa = ParseQuestActionLine(cleanLine, ".turnin ", "turnin");
                    if (qa != null)
                        step.QuestActions.Add(qa);
                }
                // .target NpcName
                else if (cleanLine.StartsWith(".target ", StringComparison.OrdinalIgnoreCase))
                {
                    step.TargetNpcName = cleanLine.Substring(".target ".Length).Trim();
                }
                // .complete QuestID >> Description (quest objective completion check)
                else if (cleanLine.StartsWith(".complete ", StringComparison.OrdinalIgnoreCase))
                {
                    var qa = ParseQuestActionLine(cleanLine, ".complete ", "complete");
                    if (qa != null)
                        step.QuestActions.Add(qa);
                }
                // .fly Destination >> Description (take taxi)
                else if (cleanLine.StartsWith(".fly ", StringComparison.OrdinalIgnoreCase))
                {
                    var flyContent = cleanLine.Substring(".fly ".Length).Trim();
                    var descIdx = flyContent.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0)
                    {
                        var desc = StripFormatting(flyContent.Substring(descIdx + 2).Trim());
                        if (string.IsNullOrEmpty(step.Description))
                            step.Description = desc;
                        flyContent = flyContent.Substring(0, descIdx).Trim();
                    }
                    step.FlyDestination = flyContent;
                }
                // .home >> Set hearthstone
                else if (cleanLine.StartsWith(".home", StringComparison.OrdinalIgnoreCase))
                {
                    step.IsSetHome = true;
                    var descIdx = cleanLine.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0)
                    {
                        var desc = StripFormatting(cleanLine.Substring(descIdx + 2).Trim());
                        if (string.IsNullOrEmpty(step.Description))
                            step.Description = desc;
                    }
                }
                // .train SpellId >> Description
                else if (cleanLine.StartsWith(".train ", StringComparison.OrdinalIgnoreCase))
                {
                    step.TrainAction = cleanLine.Substring(".train ".Length).Trim();
                    var descIdx = step.TrainAction.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0)
                    {
                        var desc = StripFormatting(step.TrainAction.Substring(descIdx + 2).Trim());
                        if (string.IsNullOrEmpty(step.Description))
                            step.Description = desc;
                        step.TrainAction = step.TrainAction.Substring(0, descIdx).Trim();
                    }
                }
                // .vendor >> sell trash to current NPC
                else if (cleanLine.StartsWith(".vendor", StringComparison.OrdinalIgnoreCase))
                {
                    step.IsVendor = true;
                    var descIdx = cleanLine.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0)
                    {
                        var desc = StripFormatting(cleanLine.Substring(descIdx + 2).Trim());
                        if (string.IsNullOrEmpty(step.Description))
                            step.Description = desc;
                    }
                }
                // .hs [Location] >> Use Hearthstone
                else if (cleanLine.StartsWith(".hs", StringComparison.OrdinalIgnoreCase)
                         && (cleanLine.Length == 3 || cleanLine[3] == ' ' || cleanLine[3] == '\t'))
                {
                    step.UseHearthstone = true;
                    var descIdx = cleanLine.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0)
                    {
                        var desc = StripFormatting(cleanLine.Substring(descIdx + 2).Trim());
                        if (string.IsNullOrEmpty(step.Description))
                            step.Description = desc;
                    }
                }
                // .use ItemId >> Use item (6948 = Hearthstone)
                else if (cleanLine.StartsWith(".use ", StringComparison.OrdinalIgnoreCase))
                {
                    var useContent = cleanLine.Substring(".use ".Length).Trim();
                    var descIdx = useContent.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0)
                    {
                        var desc = StripFormatting(useContent.Substring(descIdx + 2).Trim());
                        if (!string.IsNullOrEmpty(desc) && string.IsNullOrEmpty(step.Description))
                            step.Description = desc;
                        useContent = useContent.Substring(0, descIdx).Trim();
                    }
                    if (int.TryParse(useContent.Split(' ')[0], out var itemId))
                    {
                        step.UseItemId = itemId;
                        if (itemId == 6948) step.UseHearthstone = true;
                    }
                }
                // .mob MobName / .mob +MobName
                else if (cleanLine.StartsWith(".mob ", StringComparison.OrdinalIgnoreCase))
                {
                    var mobName = cleanLine.Substring(".mob ".Length).Trim();
                    // Strip comment suffix
                    var commentIdx = mobName.IndexOf("--", StringComparison.Ordinal);
                    if (commentIdx > 0) mobName = mobName.Substring(0, commentIdx).Trim();
                    // Strip >> suffix
                    var descIdx = mobName.IndexOf(">>", StringComparison.Ordinal);
                    if (descIdx > 0) mobName = mobName.Substring(0, descIdx).Trim();
                    // Strip + prefix (optional/additional mob)
                    if (mobName.StartsWith("+")) mobName = mobName.Substring(1).Trim();
                    if (!string.IsNullOrEmpty(mobName))
                        step.MobNames.Add(mobName);
                }
                // .collect ItemID,Qty[,QuestID,ObjIdx] --Description
                else if (cleanLine.StartsWith(".collect ", StringComparison.OrdinalIgnoreCase))
                {
                    var ci = ParseCollectLine(cleanLine);
                    if (ci != null)
                        step.CollectItems.Add(ci);
                }
                // .xp Level+XP / .xp Level-XP / .xp Level / .xp <Level
                else if (cleanLine.StartsWith(".xp ", StringComparison.OrdinalIgnoreCase))
                {
                    var xp = ParseXpLine(cleanLine);
                    if (xp != null)
                        step.XpTarget = xp;
                }
                // .isQuestComplete QuestID
                else if (cleanLine.StartsWith(".isQuestComplete ", StringComparison.OrdinalIgnoreCase))
                {
                    var idStr = cleanLine.Substring(".isQuestComplete ".Length).Trim().Split(' ')[0];
                    if (int.TryParse(idStr, out var qcId))
                    {
                        step.IsQuestComplete = true;
                        step.IsQuestCompleteId = qcId;
                    }
                }
                else if (cleanLine.StartsWith(".isQuestAvailable ", StringComparison.OrdinalIgnoreCase))
                {
                    step.IsQuestAvailableIds.AddRange(ParseQuestIdList(cleanLine.Substring(".isQuestAvailable ".Length)));
                }
                else if (cleanLine.StartsWith(".isOnQuest ", StringComparison.OrdinalIgnoreCase))
                {
                    step.IsOnQuestIds.AddRange(ParseQuestIdList(cleanLine.Substring(".isOnQuest ".Length)));
                }
                else if (cleanLine.StartsWith(".isQuestTurnedIn ", StringComparison.OrdinalIgnoreCase))
                {
                    step.IsQuestTurnedInIds.AddRange(ParseQuestIdList(cleanLine.Substring(".isQuestTurnedIn ".Length)));
                }
                else if (cleanLine.StartsWith(".money ", StringComparison.OrdinalIgnoreCase))
                {
                    var moneyRequirement = ParseMoneyLine(cleanLine);
                    if (moneyRequirement != null)
                        step.MoneyRequirements.Add(moneyRequirement);
                }
                else if (cleanLine.StartsWith(".itemcount ", StringComparison.OrdinalIgnoreCase))
                {
                    var itemCountRequirement = ParseItemCountLine(cleanLine);
                    if (itemCountRequirement != null)
                        step.ItemCountRequirements.Add(itemCountRequirement);
                }
                else if (cleanLine.StartsWith(".skipgossip", StringComparison.OrdinalIgnoreCase))
                {
                    step.SkipGossipOptions.AddRange(ParseIntegerList(cleanLine.Substring(".skipgossip".Length)));
                }
                // >> description
                else if (cleanLine.StartsWith(">>"))
                {
                    var desc = StripFormatting(cleanLine.Substring(2).Trim());
                    if (!string.IsNullOrEmpty(desc) && string.IsNullOrEmpty(step.Description))
                        step.Description = desc;
                }
                // Other unrecognized directives — skip silently
            }

            // Check step-level conditional
            if (stepConditional != null && !EvaluateConditionalExpression(stepConditional, playerClass, playerRace))
                return null;

            if (step.XpRateRequirement != null && !step.XpRateRequirement.Matches(xpRate))
                return null;

            return step;
        }

        static void ParseHeaderDirective(string line, ParsedGuide guide, ref bool isHorde)
        {
            var lower = line.ToLowerInvariant().Trim();
            if (lower.StartsWith("#name "))
                guide.Name = line.Substring("#name ".Length).Trim();
            else if (lower.StartsWith("#group "))
                guide.Group = line.Substring("#group ".Length).Trim();
            else if (lower.StartsWith("#next "))
                guide.Next = line.Substring("#next ".Length).Trim();
            else if (lower.StartsWith("#defaultfor "))
                guide.DefaultFor = line.Substring("#defaultfor ".Length).Trim();
            else if (lower == "#classic" || lower == "#era")
                guide.IsClassic = true;
            else if (lower == "#tbc")
                guide.IsTbc = true;
            else if (lower == "#wotlk")
                guide.IsWotlk = true;
            else if (lower.StartsWith("#season "))
            {
                if (int.TryParse(line.Substring("#season ".Length).Trim(), out var s))
                    guide.Season = s;
            }
        }

        static void ParseStepDirective(string line, GuideStep step)
        {
            var lower = line.ToLowerInvariant().Trim();
            if (lower.StartsWith("#completewith"))
            {
                step.CompletewithNext = true;
                var afterTag = line.Substring("#completewith".Length).Trim();
                step.CompletewithValue = string.IsNullOrEmpty(afterTag) ? "next" : afterTag;
            }
            else if (lower.StartsWith("#label "))
                step.Label = line.Substring("#label ".Length).Trim();
            else if (lower == "#loop")
                step.IsLoop = true;
            else if (lower == "#sticky")
                step.IsSticky = true;
            else if (lower == "#optional")
                step.IsOptional = true;
            else if (lower.StartsWith("#requires "))
                step.RequiresLabel = line.Substring("#requires ".Length).Trim();
            else if (lower.StartsWith("#level"))
            {
                var numPart = line.Substring("#level".Length).Trim();
                if (int.TryParse(numPart, out var lvl))
                    step.RequiredLevel = lvl;
            }
            else if (lower.StartsWith("#xprate"))
            {
                step.XpRateRequirement = ParseXpRateDirective(line);
            }
        }

        static GuideWaypoint ParseGotoLine(string line)
        {
            var content = line.Substring(".goto ".Length).Trim();
            var parts = content.Split(',');
            if (parts.Length < 3) return null;

            var wp = new GuideWaypoint { Zone = parts[0].Trim() };

            if (!float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return null;
            if (!float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return null;
            wp.MapX = x;
            wp.MapY = y;

            if (parts.Length >= 4 && float.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dist))
                wp.Dist = dist;
            if (parts.Length >= 5 && float.TryParse(parts[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var delay))
                wp.Delay = delay;

            return wp;
        }

        static GuideQuestAction ParseQuestActionLine(string line, string prefix, string action)
        {
            var content = line.Substring(prefix.Length).Trim();
            string desc = null;

            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0)
            {
                desc = StripFormatting(content.Substring(descIdx + 2).Trim());
                content = content.Substring(0, descIdx).Trim();
            }

            // Strip --comment suffix
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0)
            {
                desc = desc ?? content.Substring(commentIdx + 2).Trim();
                content = content.Substring(0, commentIdx).Trim();
            }

            // Parse "QuestID,ObjectiveIndex" e.g. ".complete 788,1"
            var parts = content.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var idPart = parts[0].Trim().Split(new[] { ' ' })[0];
            if (!int.TryParse(idPart, out var questId)) return null;
            var skipIfMissing = questId < 0;
            if (questId < 0)
                questId = Math.Abs(questId);

            int objIdx = 0;
            if (parts.Length >= 2)
                int.TryParse(parts[1].Trim(), out objIdx);

            return new GuideQuestAction
            {
                Action = action,
                QuestId = questId,
                ObjectiveIndex = objIdx,
                Description = desc,
                SkipIfMissing = skipIfMissing
            };
        }

        static GuideWaypoint ParseQuestGotoLine(string line)
        {
            var content = line.Substring(".questgoto ".Length).Trim();
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0) content = content.Substring(0, commentIdx).Trim();
            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0) content = content.Substring(0, descIdx).Trim();

            var parts = content.Split(',');
            if (parts.Length < 6) return null;

            if (!float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return null;
            if (!float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return null;
            if (!float.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dist)) return null;
            if (!int.TryParse(parts[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var questId)) return null;
            if (!int.TryParse(parts[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectiveIndex)) return null;

            var waypoint = new GuideWaypoint
            {
                Zone = parts[0].Trim(),
                MapX = x,
                MapY = y,
                Dist = dist,
                QuestId = Math.Abs(questId),
                ObjectiveIndex = objectiveIndex
            };

            if (parts.Length >= 7 &&
                int.TryParse(parts[6].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectiveMax))
            {
                waypoint.ObjectiveMax = objectiveMax;
            }

            return waypoint;
        }

        /// <summary>
        /// Parse ".collect ItemID,Qty[,QuestID,ObjIdx[,flags,profession]] --Description"
        /// </summary>
        static GuideCollectItem ParseCollectLine(string line)
        {
            var content = line.Substring(".collect ".Length).Trim();
            string desc = null;

            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0)
            {
                desc = content.Substring(commentIdx + 2).Trim();
                content = content.Substring(0, commentIdx).Trim();
            }
            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0)
            {
                desc = desc ?? StripFormatting(content.Substring(descIdx + 2).Trim());
                content = content.Substring(0, descIdx).Trim();
            }

            var parts = content.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;

            if (!int.TryParse(parts[0].Trim(), out var itemId)) return null;
            if (!int.TryParse(parts[1].Trim(), out var qty)) return null;

            var ci = new GuideCollectItem { ItemId = itemId, Quantity = qty, Description = desc };

            if (parts.Length >= 3 && int.TryParse(parts[2].Trim(), out var qid))
                ci.QuestId = qid;
            if (parts.Length >= 4 && int.TryParse(parts[3].Trim(), out var oidx))
                ci.ObjectiveIndex = oidx;

            return ci;
        }

        /// <summary>
        /// Parse ".xp Level+XP", ".xp Level-XP", ".xp Level", ".xp &lt;Level,flag"
        /// </summary>
        static GuideXpTarget ParseXpLine(string line)
        {
            var content = line.Substring(".xp ".Length).Trim();
            // Strip description
            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0) content = content.Substring(0, descIdx).Trim();
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0) content = content.Substring(0, commentIdx).Trim();

            var xp = new GuideXpTarget();

            // .xp <Level,flag
            if (content.StartsWith("<"))
            {
                var numPart = content.TrimStart('<').Split(',')[0].Trim();
                if (int.TryParse(numPart, out var lvl))
                {
                    xp.Level = lvl;
                    xp.IsBelow = true;
                    return xp;
                }
                return null;
            }

            // .xp Level+XP or .xp Level-XP or .xp Level
            var plusIdx = content.IndexOf('+');
            var minusIdx = content.IndexOf('-');

            if (plusIdx > 0)
            {
                if (int.TryParse(content.Substring(0, plusIdx), out var lvl) &&
                    int.TryParse(content.Substring(plusIdx + 1), out var xpOff))
                {
                    xp.Level = lvl;
                    xp.XpOffset = xpOff;
                    return xp;
                }
            }
            else if (minusIdx > 0)
            {
                if (int.TryParse(content.Substring(0, minusIdx), out var lvl) &&
                    int.TryParse(content.Substring(minusIdx + 1), out var xpFrom))
                {
                    xp.Level = lvl;
                    xp.XpFromLevel = xpFrom;
                    return xp;
                }
            }
            else
            {
                if (int.TryParse(content.Trim(), out var lvl))
                {
                    xp.Level = lvl;
                    return xp;
                }
            }

            return null;
        }

        static GuideMoneyRequirement ParseMoneyLine(string line)
        {
            var content = line.Substring(".money ".Length).Trim();
            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0) content = content.Substring(0, descIdx).Trim();
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0) content = content.Substring(0, commentIdx).Trim();

            if (string.IsNullOrWhiteSpace(content))
                return null;

            var isGreaterThan = content[0] == '>';
            var isLessThan = content[0] == '<';
            if (!isGreaterThan && !isLessThan)
                return null;

            var amountText = content.Substring(1).Trim();
            if (!double.TryParse(amountText, NumberStyles.Float, CultureInfo.InvariantCulture, out var goldAmount))
                return null;

            return new GuideMoneyRequirement
            {
                IsGreaterThan = isGreaterThan,
                CopperAmount = (int)Math.Round(goldAmount * 10000d, MidpointRounding.AwayFromZero)
            };
        }

        static GuideItemCountRequirement ParseItemCountLine(string line)
        {
            var content = line.Substring(".itemcount ".Length).Trim();
            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0) content = content.Substring(0, descIdx).Trim();
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0) content = content.Substring(0, commentIdx).Trim();

            var parts = content.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .ToArray();
            if (parts.Length < 2)
                return null;

            var itemIds = Regex.Matches(parts[0], @"\d+")
                .Cast<Match>()
                .Select(m => int.Parse(m.Value))
                .ToList();
            if (itemIds.Count == 0)
                return null;

            var countMatch = Regex.Match(parts[1].Replace(" ", ""), @"^([<>]?)(=?)\s*(\d+)$");
            if (!countMatch.Success || !int.TryParse(countMatch.Groups[3].Value, out var quantity))
                return null;

            var op = 0;
            if (countMatch.Groups[1].Value == "<")
                op = -1;
            else if (countMatch.Groups[1].Value == ">")
                op = 1;

            var includeBank = false;
            if (parts.Length >= 3)
            {
                var flagText = parts[2];
                includeBank = flagText == "1" || flagText.Equals("true", StringComparison.OrdinalIgnoreCase);
            }

            return new GuideItemCountRequirement
            {
                ItemIds = itemIds,
                Quantity = quantity,
                Operator = op,
                IsEqual = countMatch.Groups[2].Value == "=",
                IncludeBank = includeBank
            };
        }

        static IEnumerable<int> ParseQuestIdList(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return Enumerable.Empty<int>();

            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0) content = content.Substring(0, descIdx).Trim();
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0) content = content.Substring(0, commentIdx).Trim();

            return Regex.Matches(content, @"-?\d+")
                .Cast<Match>()
                .Select(m => int.Parse(m.Value));
        }

        static IEnumerable<int> ParseIntegerList(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return Enumerable.Empty<int>();

            var descIdx = content.IndexOf(">>", StringComparison.Ordinal);
            if (descIdx > 0) content = content.Substring(0, descIdx).Trim();
            var commentIdx = content.IndexOf("--", StringComparison.Ordinal);
            if (commentIdx > 0) content = content.Substring(0, commentIdx).Trim();

            return Regex.Matches(content, @"-?\d+")
                .Cast<Match>()
                .Select(m => int.Parse(m.Value));
        }

        static GuideXpRateRequirement ParseXpRateDirective(string line)
        {
            var content = line.Substring("#xprate".Length).Trim();
            if (string.IsNullOrWhiteSpace(content))
                return null;

            if (content.StartsWith("<", StringComparison.Ordinal))
            {
                if (double.TryParse(content.Substring(1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var max))
                {
                    return new GuideXpRateRequirement
                    {
                        MaxInclusive = max
                    };
                }

                return null;
            }

            if (content.StartsWith(">", StringComparison.Ordinal))
            {
                if (double.TryParse(content.Substring(1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var min))
                {
                    return new GuideXpRateRequirement
                    {
                        MinInclusive = min
                    };
                }

                return null;
            }

            var rangeMatch = Regex.Match(content, @"^\s*(\d+(?:\.\d+)?)\s*-\s*(\d+(?:\.\d+)?)\s*$");
            if (rangeMatch.Success &&
                double.TryParse(rangeMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rangeMin) &&
                double.TryParse(rangeMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rangeMax))
            {
                return new GuideXpRateRequirement
                {
                    MinInclusive = rangeMin,
                    MaxInclusive = rangeMax
                };
            }

            return null;
        }

        // --- Conditional Filtering ---

        static string ExtractConditional(string line, string keyword)
        {
            var idx = line.IndexOf("<<", StringComparison.Ordinal);
            if (idx < 0) return null;
            return line.Substring(idx + 2).Trim();
        }

        static string StripConditionalTag(string line)
        {
            var idx = line.IndexOf("<<", StringComparison.Ordinal);
            if (idx < 0) return line;
            return line.Substring(0, idx).Trim();
        }

        /// <summary>
        /// Check if a line passes conditional filters.
        /// Lines without << always pass.
        /// </summary>
        static bool PassesConditionalFilter(string line, string playerClass, string playerRace)
        {
            var idx = line.IndexOf("<<", StringComparison.Ordinal);
            if (idx < 0) return true;

            var tag = line.Substring(idx + 2).Trim();
            return EvaluateConditionalExpression(tag, playerClass, playerRace);
        }

        static bool EvaluateConditionalExpression(string tag, string playerClass, string playerRace)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return true;

            var groups = tag.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var group in groups)
            {
                if (EvaluateConditionalGroup(group, playerClass, playerRace))
                    return true;
            }

            return false;
        }

        static bool EvaluateConditionalGroup(string group, string playerClass, string playerRace)
        {
            var parts = group.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return true;

            foreach (var rawPart in parts)
            {
                var part = rawPart.Trim();
                if (string.IsNullOrEmpty(part))
                    continue;

                var isNegated = part.StartsWith("!");
                var token = isNegated ? part.Substring(1) : part;
                var tokenMatches = EvaluateConditionalToken(token, playerClass, playerRace);
                if (isNegated)
                    tokenMatches = !tokenMatches;

                if (!tokenMatches)
                    return false;
            }

            return true;
        }

        static bool EvaluateConditionalToken(string token, string playerClass, string playerRace)
        {
            var lower = (token ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(lower))
                return true;

            switch (lower)
            {
                case "skip":
                case "tbc":
                case "som":
                case "sod":
                case "era":
                case "classic":
                case "alliance":
                case "hardcore":
                    return false;
                case "wotlk":
                case "horde":
                case "softcore":
                    return true;
            }

            if (string.IsNullOrEmpty(playerClass))
                return true;

            var pClass = playerClass.ToLowerInvariant();
            var pRace = (playerRace ?? string.Empty).ToLowerInvariant();
            return lower == pClass || lower == pRace;
        }

        /// <summary>
        /// Evaluate a conditional tag like "Warrior/Shaman tbc", "!Warlock", "wotlk", "Orc Warrior".
        /// We always assume WotLK. Returns true if the line should be included.
        /// </summary>
        static bool EvaluateConditional(string tag, string playerClass, string playerRace)
        {
            if (string.IsNullOrWhiteSpace(tag)) return true;

            var lower = tag.ToLowerInvariant().Trim();

            // Skip lines exclusively marked for TBC (not wotlk)
            if (lower == "tbc") return false;
            // "skip" steps are always skipped
            if (lower == "skip") return false;
            // "wotlk" lines always pass
            if (lower == "wotlk") return true;
            // SoM/SoD/Era/Classic-only → skip (we're WotLK)
            if (lower == "som" || lower == "sod" || lower == "era" || lower == "classic") return false;
            // Softcore/hardcore modes — include softcore, skip hardcore
            if (lower == "softcore") return true;
            if (lower == "hardcore") return false;

            // Remove version suffixes to check class/race
            foreach (var versionTag in new[] { " wotlk", " tbc", " som", " sod", " era", " classic", " softcore", " hardcore" })
                lower = lower.Replace(versionTag, "");
            lower = lower.Trim();

            // If after removing version tags it's empty, check original for version
            if (string.IsNullOrEmpty(lower))
            {
                var origLower = tag.ToLowerInvariant();
                if (origLower.Contains("tbc") && !origLower.Contains("wotlk")) return false;
                return true;
            }

            // "Horde" / "Alliance" faction check
            if (lower == "horde") return true;
            if (lower == "alliance") return false;

            // If no class info available, include everything
            if (string.IsNullOrEmpty(playerClass))
                return true;

            var pClass = playerClass.ToLowerInvariant();
            var pRace = (playerRace ?? "").ToLowerInvariant();

            // Handle both / and space as separators: "Warrior/Shaman" or "!Hunter !Shaman"
            var parts = lower.Split(new[] { '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            bool hasNegation = parts.Any(p => p.StartsWith("!"));
            bool hasPositive = parts.Any(p => !p.StartsWith("!"));

            // If ALL parts are negations: "!Warrior !Rogue" → exclude those classes
            if (hasNegation && !hasPositive)
            {
                foreach (var part in parts)
                {
                    var p = part.Trim();
                    if (p.StartsWith("!"))
                    {
                        var excluded = p.Substring(1).ToLowerInvariant().Trim();
                        if (excluded == pClass || excluded == pRace)
                            return false;
                    }
                }
                return true;
            }

            // Positive conditions: "Warrior/Shaman" — must match one
            foreach (var part in parts)
            {
                var p = part.Trim().ToLowerInvariant();
                if (p.StartsWith("!")) continue;
                if (p == pClass || p == pRace)
                    return true;
            }

            // If only positive conditions and none matched, exclude
            if (hasPositive && !hasNegation)
                return false;

            return true;
        }

        // --- Legacy single-step parse (backward compatible) ---

        public static GuideStep Parse(string stepText, ClientVersion clientVersion)
        {
            var block = stepText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            var step = ParseStepBlock(block, null, null, 1.0);
            return step ?? new GuideStep();
        }

        // --- Formatting ---

        /// Strip RestedXP formatting codes like |T...|t, |cName|r, etc.
        public static string StripFormatting(string text)
        {
            var result = text;

            // Remove |Ttexture:size|t
            while (true)
            {
                var tStart = result.IndexOf("|T", StringComparison.OrdinalIgnoreCase);
                if (tStart < 0) break;
                var tEnd = result.IndexOf("|t", tStart + 2, StringComparison.OrdinalIgnoreCase);
                if (tEnd < 0) break;
                result = result.Substring(0, tStart) + result.Substring(tEnd + 2);
            }

            // Remove |cCOLORCODE_text|r → keep text
            while (true)
            {
                var cStart = result.IndexOf("|c", StringComparison.OrdinalIgnoreCase);
                if (cStart < 0) break;
                var rEnd = result.IndexOf("|r", cStart + 2, StringComparison.OrdinalIgnoreCase);
                if (rEnd < 0) break;

                var inner = result.Substring(cStart + 2, rEnd - cStart - 2);
                var textPart = inner;
                var underscoreIdx = inner.LastIndexOf('_');
                if (underscoreIdx >= 0 && underscoreIdx < inner.Length - 1)
                    textPart = inner.Substring(underscoreIdx + 1);
                else if (inner.Length > 8)
                    textPart = inner.Substring(8);

                result = result.Substring(0, cStart) + textPart + result.Substring(rEnd + 2);
            }

            // Remove + prefix (used for warning lines)
            if (result.StartsWith("+"))
                result = result.Substring(1);

            return result.Trim();
        }
    }
}
