# GuideMe Coordinate / NPC Fallback Plan

## Goal

`GuideMe` should recover gracefully when guide coordinates are wrong, stale, or incompatible with the current server/map calibration.

The fix must stay in the upper layer:

- no BloogBot core navigation rewrites
- no combat/core bot logic changes
- use Lua/game APIs plus GuideMe-side orchestration

## Problem

Current failure mode:

- guide step selection may be correct
- parsed `.goto` waypoint may still project to the wrong world position
- `mmaps` may fail or produce no path
- bot then runs in the wrong direction or stalls

We already improved:

- NPC-first handling for many interaction steps
- zone offset calibration from nearby NPCs
- path fallback for nearby targets

But the current fallback is still too weak for bad guide coordinates or bad zone transforms.

## Core Idea

Use runtime calibration between:

- player map coordinates from Lua
- player world coordinates from bot memory/current game state

This gives us a live transform from map space to world space.

Instead of blindly trusting static guide coordinates, GuideMe should:

1. learn the relationship between map coordinates and world coordinates at runtime
2. assign a confidence score to that calibration
3. use the calibrated transform only when confidence is good enough
4. prefer NPC/objective search when confidence is low

## Data Sources

### Lua-side

Potential useful signals:

- player current map/zone
- player normalized map coordinates
- quest log / objective state
- target availability / target distance-related signals
- nearby interactable NPC resolution where available

Possible APIs to verify/use:

- `GetPlayerMapPosition("player")`
- `GetRealZoneText()`
- `GetSubZoneText()`
- `GetZoneText()`
- `SetMapToCurrentZone()`
- `GetCurrentMapAreaID()`
- `GetNumQuestLogEntries()`
- `GetQuestLogTitle(i)`
- `GetQuestLogLeaderBoard(obj, i)`

### Bot-side

Already available:

- player world `X/Y/Z`
- target/NPC world `X/Y/Z`
- guide parsed waypoint map coordinates
- existing `CoordinateConverter`

## Proposed Architecture

### 1. Runtime Zone Calibration Layer

Add a GuideMe-side calibration component per zone/map:

- zone key
- last known player map coordinate
- last known player world coordinate
- optional list of anchor pairs
- calibration confidence

Each anchor pair is:

- `mapX/mapY`
- `worldX/worldY`
- source type: `player`, `npc`, `guide-confirmed`

### 2. Transform Model

Use staged complexity.

#### Stage A: Offset-only

Assume map-to-world transform differs only by:

- `offsetX`
- `offsetY`

This is cheap and compatible with the current approach.

#### Stage B: Affine-lite

Support:

- `scaleX`
- `scaleY`
- `offsetX`
- `offsetY`
- optional axis inversion

This handles cases where offset alone is not enough.

#### Stage C: Multi-anchor refinement

When multiple anchors exist in the same zone:

- fit transform from 2-3 anchors
- reject outliers
- compute residual error

This becomes the preferred transform when confidence is high.

## Confidence Model

Every zone calibration should expose a confidence score.

Suggested rules:

- 1 anchor only: low confidence
- 2 anchors with low error: medium confidence
- 3+ anchors with stable low residuals: high confidence
- large mismatch between predicted world position and observed NPC/player position: confidence drops

Use confidence gates:

- high: transformed waypoint navigation allowed
- medium: transformed waypoint allowed only for nearby or corroborated steps
- low: prefer NPC/objective search, avoid long blind travel

## Fallback Order

For each step:

1. If it is an NPC interaction step:
   - prefer NPC-first search
   - if NPC found, move to live NPC position
   - update calibration from NPC anchor

2. If it is an objective-linked step:
   - use live quest/objective state
   - prefer nearby relevant mobs/objects/NPCs when possible

3. If direct coordinate navigation is needed:
   - use calibrated transform only if confidence is sufficient

4. If pathing fails:
   - if target is near, use direct movement fallback
   - if target is far and confidence is low, stop blind pushing and switch to search/recovery mode

## Static Data We Can Use

Static anchors can help bootstrap weak zones.

Potential sources:

- RXP guide NPC names and their early quest flow positions
- WoW wiki / Wowhead / archive coordinate data
- innkeepers
- vendors
- class trainers
- starter quest NPCs

Static data should be treated as seed data, not ground truth.

Best use:

- bootstrap calibration when no runtime anchors exist yet
- confirm or reject a runtime transform

## Proposed Implementation Order

### Phase 1

Build a calibration data model and logging only.

Deliverables:

- per-zone calibration state
- anchor collection
- confidence logging
- no behavior change yet beyond diagnostics

### Phase 2

Use runtime player map/world pairs to improve coordinate projection.

Deliverables:

- offset-based runtime calibration
- transformed waypoint preview logs
- confidence score

### Phase 3

Harden NPC-first fallback.

Deliverables:

- NPC steps never blindly trust `.goto` first
- moving to live NPC position updates calibration
- nearby NPC fallback when transformed waypoint confidence is low

### Phase 4

Add affine-lite transform and residual/error checks.

Deliverables:

- better cross-server map mismatch handling
- reduced wrong-direction runs

### Phase 5

Optional static anchor dataset.

Deliverables:

- seed anchors for common zones
- especially starter zones and high-frequency vendors/trainers

## Risks

- bad anchors can poison the transform
- one-point offset may look correct locally but drift badly elsewhere in the zone
- private server map variants may differ across subzones or map IDs
- static wiki data may not match the server exactly

Mitigation:

- confidence score
- outlier rejection
- never trust low-confidence transform for long-distance travel
- keep NPC-first as a stronger fallback than blind transformed travel

## Immediate Next Step

When implementation resumes, start with:

1. calibration state model
2. logging current player map/world pair
3. confidence skeleton
4. transformed waypoint preview without changing movement behavior yet

That gives safe diagnostics before changing runtime movement decisions.
