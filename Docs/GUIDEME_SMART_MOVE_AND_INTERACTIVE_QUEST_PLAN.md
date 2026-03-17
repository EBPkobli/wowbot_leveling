# GuideMe Smart Move And Interactive Quest Plan

## Goal

GuideMe should move like a sensible guide executor:

- no blind long runs to obviously wrong coordinates
- no repeated wall-running when coordinate confidence is weak
- stronger NPC/objective-first recovery
- support for quest-item / interactable quest steps in the upper layer

This stays outside core BloogBot logic.

## Priority

First priority:

- fix smart movement / navigation behavior
- reduce dumb movement and wrong-direction travel

Second priority:

- support interactive quest steps driven by quest items or object use

## Smart Move Principles

GuideMe should not treat every `.goto` as equally trustworthy.

Movement should be decided by:

1. step type
2. coordinate confidence
3. live game state
4. NPC/objective availability

## Smart Move Decision Order

For each step, movement should follow this order.

### 1. NPC-first for interaction steps

If the step is mainly:

- `.accept`
- `.turnin`
- `.vendor`
- `.home`
- trainer / gossip / talk actions

then movement should prefer:

- live NPC lookup
- live NPC position
- only then guide coordinates as fallback

### 2. Objective-first for grind / collect / use steps

If the step is mainly:

- `.complete`
- `.collect`
- `.questgoto`
- `.use`

then movement should prefer:

- relevant nearby mobs
- nearby quest objects
- nearby target NPCs or objects tied to the objective
- only then transformed guide coordinates

### 3. Coordinate confidence gate

Guide coordinates should only drive long travel when calibration confidence is acceptable.

If confidence is low:

- no long blind running
- no repeated push into the same wrong direction
- switch to search / recovery mode earlier

## Smart Move Recovery Modes

### Recovery A: Nearby search

When pathing or coordinate trust is weak:

- search for target NPC by name
- search for relevant grind mobs
- search for quest objects if we can model them

### Recovery B: Direct local move

If a live target is close:

- move directly toward the live world position

This is already partly present and should be expanded.

### Recovery C: Calibrated coordinate move

If there is enough zone calibration confidence:

- project the guide waypoint through the runtime transform
- use that transformed waypoint

### Recovery D: Abort dumb push

If repeated movement attempts do not reduce distance meaningfully:

- stop blind movement
- log why
- switch to fallback search mode

This is critical for avoiding visibly stupid behavior.

## Signals Smart Move Should Track

GuideMe should log and react to:

- target distance trend
- whether distance is shrinking
- repeated path build failures
- repeated fallback-to-next-waypoint events
- stuck counter frequency
- confidence of zone calibration

If distance does not improve over multiple ticks:

- downgrade coordinate trust
- try a different fallback

## Planned Smart Move Enhancements

### Phase 1: Better movement diagnostics

Add logs for:

- why this movement mode was chosen
- confidence level
- distance-to-target trend
- path failure count
- fallback mode chosen

Status:

- completed
- smart move mode, confidence, path failure count, direct fallback count and distance trend are now logged

### Phase 2: Anti-dumb-move guardrails

Add rules like:

- if distance is not shrinking, stop repeating the same move plan
- if path fails repeatedly, stop trusting that destination blindly
- if target is interaction-based, re-check NPC first before continuing movement

Status:

- completed
- interaction steps now switch back to NPC search when movement makes no meaningful progress
- nearby live NPC reacquired through Lua targeting now overrides suspicious world-position pushes
- stalled interaction movement near the target now attempts direct interaction instead of continuing blind movement

### Phase 3: Confidence-driven movement

Integrate the coordinate calibration plan:

- low confidence -> search-first
- medium confidence -> nearby transformed move only
- high confidence -> transformed waypoint travel allowed

Status:

- completed
- calibration confidence now comes from runtime anchor consistency, not only anchor count
- low confidence blocks long transformed coordinate pushes
- medium confidence allows transformed waypoint travel only for nearby movement
- high confidence allows transformed waypoint travel normally

### Phase 4: Zone memory

Keep recent successful anchors and movement outcomes per zone:

- successful NPC calibration points
- repeated bad guide waypoint patterns
- last reliable transform

This should make repeated runs less dumb.

Status:

- completed
- zone calibration state now remembers the last reliable transform
- repeated bad transformed waypoint signatures are remembered and avoided
- successful NPC calibrations are counted and retained per zone
- smart move logs now expose zone-memory impact via bad waypoint counts

## Interactive Quest Model

There are quest steps where the player must:

- use a quest item
- target a mob/object
- click a world object
- trigger an area interaction
- apply an item repeatedly until objective progress changes

Examples:

- fire extinguisher quests
- quest bombs
- disguise/whistle/cage/net items
- planting or activating objects

## How Interactive Quest Steps Should Be Modeled

Treat them as explicit upper-layer elements.

Needed guide/runtime concepts:

- `use item`
- `target object/npc`
- `move to area`
- `interact object`
- `wait for cast/channel/result`
- `confirm objective progress changed`

## Parser / Model Direction

Eventually the parser/evaluator should distinguish:

- `.use`
- item-driven objective steps
- object interaction steps
- area-based objective triggers

And the resolver should mark them active only when:

- quest is active
- objective is incomplete
- required quest item exists or can be confirmed

## Runtime Strategy For Interactive Quests

For an interactive quest step:

1. confirm quest is active
2. confirm objective still incomplete
3. confirm required item exists
4. move to target area / object / npc
5. stop movement
6. use item or interact
7. verify progress changed through Lua
8. repeat only while progress is changing or targets remain valid

Do not spam item use blindly.

## Completion Rules

Interactive quest execution should stop when:

- objective is complete
- quest shows complete
- progress stops changing and no valid target remains
- item is missing

## Risks

- item-use quests are highly varied
- some require a target, others require no target
- some require object interaction before item use
- some require area proximity

So the right first step is not “support every interactive quest”, but:

- build the model
- log the state
- support common patterns first

## Immediate Next Technical Focus

Before interactive quest support, finish smart movement first.

Implementation order:

1. smarter move diagnostics
2. anti-dumb-move guardrails
3. confidence-driven coordinate fallback
4. stronger NPC/objective-first recovery
5. interactive quest element model
6. runtime `.use` / object interaction execution

## Definition Of Success

GuideMe should:

- avoid obvious wrong-direction runs
- stop repeating bad movement decisions
- prefer live world truth over bad static coordinates
- handle common quest-item interactions without core bot changes
