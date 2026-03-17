# WoW WotLK 3.3.5a Quest API Agent Guide
Purpose: teach an agent how to understand WoW WotLK 3.3.5a quest APIs well enough to build a robust **guide resume system** that starts from the **best matching step**, not blindly from step 1.

This document is written for an implementation agent. It focuses on:
- reading current quest log state
- reading quest objective progress
- reading completed quest history
- understanding quest-related NPC interaction APIs
- designing a reliable step-matching / resume engine

---

# 1) Problem Statement

A naive guide system behaves like this:

- user clicks "Start Guide"
- guide always begins from step 1
- guide assumes nothing has already been done

That is not good enough.

A correct resume system must handle cases like:

- the character is already level 3, 5, 10, or higher
- some quests are already accepted
- some quests are already completed
- a quest objective is partially done
- the user stopped mid-zone and restarted later
- the character manually did part of the guide outside the bot

## Desired behavior

When the guide starts, it should:

1. inspect the current quest log
2. inspect current objective progress
3. inspect completed quest history
4. compare that state to guide step conditions
5. choose the best matching guide step
6. resume from there

This document explains the APIs and architecture needed for that.

---

# 2) High-Level Strategy

The most important design rule is:

**Do not store guide progress only as a step number.**

Instead, each guide step should be defined by machine-readable conditions such as:

- which quests should already be completed
- which quest should currently be active
- what objective text should exist
- what objective progress should be present
- whether the quest should be complete / incomplete
- optional zone or NPC context

That way, the system can determine the correct step from the live character state.

---

# 3) Core APIs for Resume Logic

These are the most important quest APIs for a step resume engine in WotLK 3.3.5a.

## 3.1 `GetNumQuestLogEntries()`

### Purpose
Returns quest log counts.

### Request
```lua
numEntries, numQuests = GetNumQuestLogEntries()
```

### Response
- `numEntries`: total visible entries in the quest log, including headers
- `numQuests`: total number of quests

### Why it matters
This is the starting point for scanning the quest log.

### Important note
Not every quest log entry is a real quest.
Some entries are headers/categories.
You must inspect each entry with `GetQuestLogTitle(index)` and skip headers.

---

## 3.2 `GetQuestLogTitle(questLogIndex)`

### Purpose
Reads one quest log entry.

### Request
```lua
title, level, suggestedGroup, isHeader, isCollapsed, isComplete, frequency, questID = GetQuestLogTitle(questLogIndex)
```

### Response
- `title`: quest title
- `level`: quest level
- `suggestedGroup`: suggested group size
- `isHeader`: true-like if the entry is a header
- `isCollapsed`: true-like if the header is collapsed
- `isComplete`: quest completion state
  - typically `1` = complete
  - typically `-1` = failed
  - typically `nil` = not complete
- `frequency`: repeat/frequency information
- `questID`: quest identifier

### Why it matters
This is the main API for reading active quests from the quest log.

### Resume use
Use it to build a normalized list of active quests with:
- quest log index
- title
- quest ID
- completion state

---

## 3.3 `SelectQuestLogEntry(questLogIndex)`

### Purpose
Sets a quest log entry as the currently selected quest.

### Request
```lua
SelectQuestLogEntry(questLogIndex)
```

### Response
No return value.

### Why it matters
Some quest APIs operate on the currently selected quest.
Call this before using selected-quest APIs.

### Typical use
Before:
- `GetQuestLogQuestText()`
- reward inspection APIs
- some selected quest state APIs

---

## 3.4 `GetNumQuestLeaderBoards([questLogIndex])`

### Purpose
Returns the number of objective lines for a quest.

### Request
```lua
numObjectives = GetNumQuestLeaderBoards()
-- or
numObjectives = GetNumQuestLeaderBoards(questLogIndex)
```

### Response
- `numObjectives`: number of objective entries

### Why it matters
A quest can have multiple objectives.
You need this count before iterating them.

### Resume use
For each active quest, read all its objective rows.

---

## 3.5 `GetQuestLogLeaderBoard(objectiveIndex, [questLogIndex])`

### Purpose
Reads one objective line for a quest.

### Request
```lua
desc, objectiveType, done = GetQuestLogLeaderBoard(objectiveIndex)
-- or
desc, objectiveType, done = GetQuestLogLeaderBoard(objectiveIndex, questLogIndex)
```

### Response
- `desc`: objective text, example:
  - `"Wolves Slain: 2/10"`
  - `"Collect Candles: 4/8"`
- `objectiveType`: objective type
- `done`: whether this objective is completed

### Why it matters
This is one of the most important APIs in the whole system.

### Resume use
This lets the guide understand:
- which quest is currently in progress
- how far it is progressed
- whether the guide should skip early steps
- whether the guide should jump to a later step

### Example
If a guide step expects:
- quest ID `18`
- objective text containing `"Defias Thugs slain"`
- progress at least `4/10`

Then `GetQuestLogLeaderBoard()` can prove the user is already partway through that step.

---

## 3.6 `QueryQuestsCompleted()`

### Purpose
Requests completed quest history from the server.

### Request
```lua
QueryQuestsCompleted()
```

### Response
No immediate return value.

### Important behavior
This is asynchronous.
After calling it, wait for:
- `QUEST_QUERY_COMPLETE`

Only after that should you call:
- `GetQuestsCompleted()`

### Why it matters
Without completed quest history, the guide may think the character still needs early quests that are already done.

---

## 3.7 `GetQuestsCompleted()`

### Purpose
Returns completed quest IDs after the query has completed.

### Request
```lua
completed = { GetQuestsCompleted() }
```

### Response
A table keyed by quest ID. Example:

```lua
{
  [7] = "TRUE",
  [15] = "TRUE",
  [298] = "TRUE",
}
```

### Why it matters
This is critical for skipping already-finished guide sections.

### Resume use
If guide steps 1–4 require quests already present in the completed quest set, the system can safely skip them and continue later.

---

## 3.8 `GetQuestLogQuestText()`

### Purpose
Returns full quest description and objective text for the selected quest.

### Request
```lua
description, objectives = GetQuestLogQuestText()
```

### Response
- `description`: quest description
- `objectives`: objective text block

### Why it matters
Useful when title-only matching is too weak.
Can be used as a fallback for richer quest context.

---

## 3.9 `GetQuestLink(questLogIndex)`

### Purpose
Returns a clickable quest link string.

### Request
```lua
questLink = GetQuestLink(questLogIndex)
```

### Response
- `questLink`: quest link string

### Why it matters
Not essential for matching, but useful for:
- logging
- debugging
- telemetry
- agent diagnostics

---

## 3.10 `GetQuestLogSelection()`

### Purpose
Returns the current selected quest log index.

### Request
```lua
selectedIndex = GetQuestLogSelection()
```

### Response
- `selectedIndex`: selected quest log entry index

### Why it matters
Mostly useful for debugging selected-quest context.

---

# 4) Additional Quest State APIs

These APIs are helpful but not as critical as the core resume set.

## 4.1 `IsCurrentQuestFailed()`

### Purpose
Returns whether the current quest is failed.

### Request
```lua
failed = IsCurrentQuestFailed()
```

### Response
- `failed`: current quest failed state

### Use
Helpful for edge cases, especially in escort or timed quest handling.

---

## 4.2 `IsQuestCompletable()`

### Purpose
Returns whether the current quest can be completed in the current interaction context.

### Request
```lua
canComplete = IsQuestCompletable()
```

### Response
- `canComplete`: completion state

### Use
Useful near quest turn-in logic.

---

# 5) NPC Quest Interaction APIs

These APIs matter when interacting with quest NPCs or gossip windows.
They are not the main source of resume logic, but they are needed for quest flow support.

## 5.1 `GetNumAvailableQuests()`

### Purpose
Returns how many quests the current NPC offers.

### Request
```lua
count = GetNumAvailableQuests()
```

### Response
- `count`: number of available quests

---

## 5.2 `GetNumActiveQuests()`

### Purpose
Returns how many active/progress/turn-in quests the current NPC has for the player.

### Request
```lua
count = GetNumActiveQuests()
```

### Response
- `count`: number of active quests on this NPC

---

## 5.3 `GetAvailableTitle(index)`

### Purpose
Returns the title of one available quest on the current NPC.

### Request
```lua
title = GetAvailableTitle(index)
```

### Response
- `title`: quest title

---

## 5.4 `GetAvailableLevel(index)`

### Purpose
Returns the level of one available quest on the current NPC.

### Request
```lua
level = GetAvailableLevel(index)
```

### Response
- `level`: quest level

---

## 5.5 `GetAvailableQuestInfo(index)`

### Purpose
Returns basic properties of an available quest.

### Request
```lua
isTrivial, isDaily, isRepeatable = GetAvailableQuestInfo(index)
```

### Response
- `isTrivial`
- `isDaily`
- `isRepeatable`

### Use
Useful when deciding whether the quest is relevant to the guide.

---

## 5.6 `SelectAvailableQuest(index)`

### Purpose
Selects one offered quest from the NPC quest greeting.

### Request
```lua
SelectAvailableQuest(index)
```

### Response
No return value.

---

## 5.7 `SelectActiveQuest(index)`

### Purpose
Selects one active quest from the NPC quest greeting.

### Request
```lua
SelectActiveQuest(index)
```

### Response
No return value.

---

## 5.8 `AcceptQuest()`

### Purpose
Accepts the currently offered quest.

### Request
```lua
AcceptQuest()
```

### Response
No return value.

---

## 5.9 `SelectGossipAvailableQuest(index)`

### Purpose
Selects an available quest from a gossip window.

### Request
```lua
SelectGossipAvailableQuest(index)
```

### Response
No return value.

---

## 5.10 `SelectGossipActiveQuest(index)`

### Purpose
Selects an active quest from a gossip window.

### Request
```lua
SelectGossipActiveQuest(index)
```

### Response
No return value.

---

# 6) Reward and Completion APIs

These are less important for guide step matching, but good to know for full quest flow support.

## Common reward-related APIs
- `GetNumQuestChoices()`
- `GetNumQuestRewards()`
- `GetNumQuestItems()`
- `GetQuestItemInfo(type, index)`
- `GetQuestItemLink(type, index)`
- `GetRewardMoney()`
- `GetRewardXP()`
- `GetRewardSpell()`
- `GetRewardTalents()`
- `GetRewardHonor()`
- `GetRewardArenaPoints()`
- `GetRewardText()`
- `GetRewardTitle()`
- `GetQuestReward(rewardIndex)`

## Why they matter
These APIs become useful if the agent must also:
- inspect quest rewards
- choose a quest reward
- complete full NPC quest reward flows

## Why they are lower priority
For a **resume engine**, the key need is:
- what quests are active
- what progress exists
- what quests are completed

Rewards are important later, but not required for version 1 of a resume matcher.

---

# 7) Quest Watch / Tracking APIs

Optional APIs if the system uses the watch list.

## Main watch APIs
- `GetNumQuestWatches()`
- `GetQuestIndexForWatch(watchIndex)`
- `IsQuestWatched(questIndex)`
- `AddQuestWatch(questIndex)`
- `RemoveQuestWatch(questIndex)`
- `ShiftQuestWatches(id1, id2)`
- `SortQuestWatches()`

## Typical use
- automatically watch important guide quests
- inspect what the user is currently tracking

## Resume relevance
Low to medium.
Useful for UX, but not required for step determination.

---

# 8) Data the Agent Should Build at Runtime

The APIs themselves are not enough.
The agent should normalize them into a clean runtime state object.

## Recommended runtime state structure

```json
{
  "activeQuests": [
    {
      "questLogIndex": 3,
      "questId": 18,
      "title": "Brotherhood of Thieves",
      "level": 4,
      "isComplete": false,
      "isFailed": false,
      "objectives": [
        {
          "index": 1,
          "desc": "Defias Thugs slain: 4/10",
          "objectiveType": "monster",
          "done": false,
          "parsed": {
            "current": 4,
            "required": 10
          }
        }
      ]
    }
  ],
  "completedQuestIds": [7, 15, 298]
}
```

## Why normalize?
Because guide matching should not repeatedly call raw APIs.
Instead:
1. read raw game APIs
2. normalize once
3. match many guide steps against the normalized state

---

# 9) Recommended Guide Step Model

Guide steps should not be plain text only.

A weak guide step looks like:
```json
{
  "step": 5,
  "text": "Kill wolves"
}
```

That is not enough for resume.

A strong guide step should look more like this:

```json
{
  "step": 5,
  "name": "Kill wolves for objective progress",
  "requiredCompletedQuestIds": [7, 15],
  "requiredActiveQuestIds": [18],
  "requiredNotCompletedQuestIds": [18],
  "objectiveMatchers": [
    {
      "questId": 18,
      "containsText": "Wolves Slain",
      "minCurrent": 2,
      "maxCurrent": 9,
      "requiredTotal": 10,
      "mustBeDone": false
    }
  ],
  "optionalZone": "Elwynn Forest",
  "priority": 100
}
```

## Why this is better
Because the step becomes machine-matchable:
- completed quest prerequisites
- active quest presence
- objective text / progress
- zone context
- completion expectations

---

# 10) Resume Matching Strategy

The best resume strategy is not:

- begin at step 1
- walk forward until something looks right

That is too fragile.

Instead, use **state-based scoring**.

## Step scoring signals

### Strong signals
- required completed quests are present
- required active quest exists
- objective text matches
- objective progress is inside expected range
- quest completion state matches expectation

### Medium signals
- quest title matches
- quest level is plausible
- player zone matches expected zone

### Weak signals
- nearby NPC matches
- player level roughly matches guide level band
- watched quest status matches guide expectations

## Recommendation
Score all steps, sort descending, choose the best valid step above a threshold.

---

# 11) Recommended Matching Algorithm

Pseudo-logic:

```text
1. Query completed quests
2. Wait for QUEST_QUERY_COMPLETE
3. Build completed quest set
4. Scan quest log entries
5. Skip headers
6. For each real quest:
   a. read quest ID, title, complete state
   b. read objective count
   c. read objective rows
   d. normalize parsed progress
7. Build runtime quest state object
8. For each guide step:
   a. score completed quest requirements
   b. score active quest requirements
   c. score objective matchers
   d. score zone/context matchers
   e. reject impossible steps
9. Sort candidate steps by score descending
10. Pick best step above confidence threshold
11. Resume there
12. If no step crosses threshold, fallback to earliest safe step
```

---

# 12) Parsing Objective Progress

One common issue:
`GetQuestLogLeaderBoard()` often returns objective text like:

- `"Wolves Slain: 2/10"`
- `"Bandanas: 4/8"`
- `"Talk to Marshal McBride"`

Some objectives are numeric, some are not.

## Recommendation
Build a parser that tries to detect numeric progress.

Example normalized objective:
```json
{
  "desc": "Wolves Slain: 2/10",
  "done": false,
  "parsed": {
    "hasNumericProgress": true,
    "current": 2,
    "required": 10
  }
}
```

If parsing fails:
```json
{
  "desc": "Talk to Marshal McBride",
  "done": false,
  "parsed": {
    "hasNumericProgress": false
  }
}
```

## Why this matters
Numeric objectives allow much stronger step matching.

---

# 13) Recommended Runtime Pipeline

A clean implementation pipeline should look like this:

## Phase 1 — Completed Quest Collection
- call `QueryQuestsCompleted()`
- wait for `QUEST_QUERY_COMPLETE`
- call `GetQuestsCompleted()`
- build completed quest set

## Phase 2 — Active Quest Scan
- call `GetNumQuestLogEntries()`
- iterate every entry
- call `GetQuestLogTitle(i)`
- ignore headers
- create normalized active quest objects

## Phase 3 — Objective Scan
For each active quest:
- call `GetNumQuestLeaderBoards(i)`
- loop objectives
- call `GetQuestLogLeaderBoard(j, i)`
- parse description/progress
- attach normalized objective list

## Phase 4 — Step Matching
For each guide step:
- evaluate prerequisite completed quests
- evaluate active quest presence
- evaluate objective matchers
- compute score
- collect candidate

## Phase 5 — Resume Selection
- sort by score descending
- choose best candidate above threshold
- set current guide step

---

# 14) Edge Cases the Agent Must Handle

## 14.1 Quest log headers
Not all quest log entries are quests.
Always skip entries where:
```lua
isHeader == true
```

## 14.2 Collapsed headers
Quest categories may be collapsed.
Depending on implementation details, visible entry iteration may be affected.
Do not assume all entries are plain quests.

## 14.3 Async completed quest query
Do not call `GetQuestsCompleted()` immediately after `QueryQuestsCompleted()`.
Wait for:
- `QUEST_QUERY_COMPLETE`

## 14.4 Objective text localization
Objective text can vary by client language.
If possible, prefer:
- quest ID
- guide-authored stable metadata
over raw text-only matching

If text matching is needed:
- normalize whitespace
- lowercase safely
- strip punctuation carefully
- use contains / pattern rules rather than exact raw string equality

## 14.5 Same quest, different guide steps
A single quest may correspond to multiple guide steps:
- accept quest
- do first objective segment
- finish objective
- turn in quest

Therefore:
- title alone is not enough
- even quest ID alone is not enough
- objective progress is often the deciding factor

## 14.6 Failed quests
Escort or timed quests may fail.
If `isComplete == -1` or `IsCurrentQuestFailed()` indicates failure, the guide may need a fallback or recovery step.

## 14.7 No strong match
Sometimes no step matches strongly.
In that case:
- prefer the earliest safe step
- or a zone entry / sync step
- avoid blindly jumping too far forward

---

# 15) Confidence and Thresholding

Do not choose a step just because it has the highest score.
It should also cross a confidence threshold.

## Example
If top candidates score:
- step 5 = 42
- step 6 = 41
- step 18 = 39

and all are weak matches, then confidence is low.
The system should:
- either use a fallback sync step
- or choose a conservative earlier step

## Recommendation
Use:
- a minimum score threshold
- optional tie-break rules
- conservative fallback logic

---

# 16) Minimal Viable Version (Version 1)

If building the first working version, only implement this small set.

## Required APIs
- `GetNumQuestLogEntries()`
- `GetQuestLogTitle(index)`
- `GetNumQuestLeaderBoards(index)`
- `GetQuestLogLeaderBoard(objectiveIndex, index)`
- `QueryQuestsCompleted()`
- `GetQuestsCompleted()`

## Strongly recommended
- `SelectQuestLogEntry(index)`
- `GetQuestLogQuestText()`

## Optional later
- NPC quest greeting APIs
- gossip quest APIs
- reward APIs
- watch APIs

## Why this is enough
Because these APIs already provide:
- active quests
- quest IDs
- quest completion state
- objective progress
- completed quest history

That is enough to build a solid guide resume engine.

---

# 17) Recommended Internal Modules

For a clean implementation, split the system into modules.

## 17.1 QuestStateReader
Responsible for:
- querying completed quests
- reading the quest log
- reading objective progress
- returning normalized runtime state

## 17.2 ObjectiveParser
Responsible for:
- parsing objective text
- extracting `current/required` if possible
- classifying objective style

## 17.3 GuideStepMatcher
Responsible for:
- scoring guide steps against runtime state
- rejecting invalid steps
- ranking candidates

## 17.4 ResumeResolver
Responsible for:
- selecting the final step
- applying fallback rules
- returning the final resume result

## 17.5 TelemetryLogger
Responsible for:
- logging current quest state
- logging candidate scores
- logging chosen step and confidence
- making debugging easier

---

# 18) Example Runtime Scan Pseudocode

```lua
local function BuildQuestRuntimeState()
    local state = {
        activeQuests = {},
        completedQuestIds = {}
    }

    -- completed quests should already be queried and ready
    local completed = { GetQuestsCompleted() }
    for questId, value in pairs(completed) do
        state.completedQuestIds[questId] = true
    end

    local numEntries, numQuests = GetNumQuestLogEntries()

    for i = 1, numEntries do
        local title, level, suggestedGroup, isHeader, isCollapsed, isComplete, frequency, questID =
            GetQuestLogTitle(i)

        if not isHeader and questID then
            local quest = {
                questLogIndex = i,
                questId = questID,
                title = title,
                level = level,
                isComplete = (isComplete == 1),
                isFailed = (isComplete == -1),
                objectives = {}
            }

            local objectiveCount = GetNumQuestLeaderBoards(i) or 0
            for j = 1, objectiveCount do
                local desc, objectiveType, done = GetQuestLogLeaderBoard(j, i)

                table.insert(quest.objectives, {
                    index = j,
                    desc = desc,
                    objectiveType = objectiveType,
                    done = done and true or false
                })
            end

            table.insert(state.activeQuests, quest)
        end
    end

    return state
end
```

---

# 19) Example Step Matcher Pseudocode

```lua
local function ScoreStep(step, state)
    local score = 0
    local valid = true

    -- completed quest requirements
    if step.requiredCompletedQuestIds then
        for _, questId in ipairs(step.requiredCompletedQuestIds) do
            if state.completedQuestIds[questId] then
                score = score + 20
            else
                valid = false
            end
        end
    end

    -- active quest requirements
    if step.requiredActiveQuestIds then
        for _, questId in ipairs(step.requiredActiveQuestIds) do
            local found = false
            for _, quest in ipairs(state.activeQuests) do
                if quest.questId == questId then
                    found = true
                    score = score + 25
                    break
                end
            end
            if not found then
                valid = false
            end
        end
    end

    -- objective matchers
    if step.objectiveMatchers then
        for _, matcher in ipairs(step.objectiveMatchers) do
            local matched = false

            for _, quest in ipairs(state.activeQuests) do
                if quest.questId == matcher.questId then
                    for _, objective in ipairs(quest.objectives) do
                        if objective.desc and string.find(string.lower(objective.desc), string.lower(matcher.containsText or ""), 1, true) then
                            matched = true
                            score = score + 30

                            if matcher.mustBeDone ~= nil then
                                if objective.done == matcher.mustBeDone then
                                    score = score + 15
                                else
                                    score = score - 10
                                end
                            end
                        end
                    end
                end
            end

            if not matched then
                valid = false
            end
        end
    end

    return valid, score
end
```

---

# 20) Example Final Resolver Pseudocode

```lua
local function ResolveBestGuideStep(guideSteps, runtimeState)
    local candidates = {}

    for _, step in ipairs(guideSteps) do
        local valid, score = ScoreStep(step, runtimeState)
        if valid then
            table.insert(candidates, {
                step = step,
                score = score
            })
        end
    end

    table.sort(candidates, function(a, b)
        return a.score > b.score
    end)

    local top = candidates[1]
    if not top then
        return nil, "NO_MATCH"
    end

    if top.score < 40 then
        return nil, "LOW_CONFIDENCE"
    end

    return top.step, "OK"
end
```

---

# 21) Compact API Table

| API | Input | Output | Why It Matters |
|---|---|---|---|
| `GetNumQuestLogEntries()` | none | `numEntries, numQuests` | start quest log scan |
| `GetQuestLogTitle(index)` | quest log index | title, state, quest ID | read active quests |
| `SelectQuestLogEntry(index)` | quest log index | none | selected quest context |
| `GetNumQuestLeaderBoards(index)` | quest log index | objective count | know how many objective rows to read |
| `GetQuestLogLeaderBoard(i, index)` | objective index, quest index | desc, type, done | read objective progress |
| `QueryQuestsCompleted()` | none | async request | start completed quest query |
| `GetQuestsCompleted()` | none | completed quest set | skip already-finished guide sections |
| `GetQuestLogQuestText()` | selected quest context | description, objectives | richer fallback quest context |
| `GetNumAvailableQuests()` | none | count | NPC offered quests |
| `GetNumActiveQuests()` | none | count | NPC active quests |
| `SelectAvailableQuest(index)` | NPC quest index | none | select offered quest |
| `SelectActiveQuest(index)` | NPC quest index | none | select active NPC quest |
| `AcceptQuest()` | none | none | accept quest |

---

# 22) Final Recommendation

If the goal is specifically:

- inspect the player’s current state
- determine where the guide should continue
- avoid restarting from step 1
- recover correctly when the player already did part of the guide

then the most valuable API combination is:

- `GetNumQuestLogEntries()`
- `GetQuestLogTitle(index)`
- `GetNumQuestLeaderBoards(index)`
- `GetQuestLogLeaderBoard(objectiveIndex, index)`
- `QueryQuestsCompleted()`
- `GetQuestsCompleted()`

This gives the system everything it needs for a solid version 1 resume engine:
- active quests
- quest IDs
- completion state
- objective progress
- completed quest history

The most important architectural rule is:

**Match guide steps against live quest state. Do not trust step number alone.**

---

# 23) Agent Instructions

When implementing resume logic:

- do not restart from step 1 by default
- always inspect completed quests first
- always inspect active quests next
- always inspect objective progress
- normalize all raw quest data into a runtime state object
- match guide steps against runtime state
- choose the best valid step with confidence
- use a conservative fallback when confidence is low

When implementing step matching:

- prefer quest ID over title
- prefer objective progress over title-only matching
- use completed quest history as a strong signal
- treat headers carefully
- handle async quest-completed querying correctly

When debugging:

- log raw quest log scan results
- log completed quest IDs
- log objective lines exactly as read
- log candidate step scores
- log why the final step was chosen
