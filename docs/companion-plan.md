# A companion that plays like a person: research and plan

> Status 29 December 2026: idea stored, not being built. The owner decided to keep the notes for later. Suggested start
> if it is taken up: phases 0 and 1. Open: teammate or tester (suggested: teammate with a "Tester" preset), strength
> (slightly weaker than a player), teleport only as a last resort.

Written 28 December 2026. Research and planning only: no code was changed and no game was started.

How to read the claims:

- **[S1]** and so on: taken from a source in section 9.
- **[code]**: read in our code, the decompiled game, or a saved script dump.
- **[judgment]**: my own opinion. **[guess]**: a number or claim that nobody has measured yet.

Paths starting with `Shared/`, `Companion/` and `Game/` are inside `SSMP-Test-Harness/SSMPTestHarness/`.

---

## 1. Summary

**The goal.** The companion should pass for a second player: it keeps up, fights sensibly, makes human mistakes, and does not need rescuing or teleporting.

**What we have.** A sound base. It plays with real button presses, its decisions are separate from the game and can be tested without it, and it can follow the player's recorded path. Its weak points are all in what it knows. It has no map of the room, it sees danger only as "something harmful is close", and it does not simulate its own jumps.

**Recommended design: a hierarchical state machine with four layers.**

1. **Perception** builds a picture of the world and hands it over late, as human eyes would.
2. **Decision** is a hierarchical state machine: a few top-level modes (travel, fight, help a friend, and so on), each with its own small states. Inside a fight, a scoring step chooses between the sensible actions.
3. **Movement** turns "go there" or "dodge this" into runs, jumps and dashes, using a room map and a small simulation of the hero.
4. **Input** presses the buttons, with human timing.

**Why this and not something else**

| Option | What the sources say | Verdict for us |
|---|---|---|
| Flat state machine (today) | Simple, but adding states to one with 10 to 30 states becomes "extremely difficult and error-prone" [S1] | We have 11 states and need about 25. It would not hold up. |
| **Hierarchical state machine** | States contain smaller state machines, so an interruption can return to what was going on. Gives more structural control [S1] | **Chosen.** Fits "interrupted by a dodge, then carry on". Easy to log and to explain. |
| Behavior tree (a priority list of behaviors, checked from the top each time) | Easy to extend, but not always the best choice [S1]. Final Fantasy XV combined both: trees for sequences, state machines for stable cycles [S2] | Would work too. No gain at our size, and it means rewriting tested code. [judgment] |
| Utility scoring (each option gets a score) | Good for nuance. "Dual utility" first picks the most important group, then picks at random among its good options, which avoids both predictable and silly choices [S3] | **Used inside the fight states only**, where several answers are acceptable. |
| Planning (GOAP, HTN) | Finds its own sequences of actions [S1] | Too much for goals this simple. [judgment] |
| Machine learning | Needs a fast copy of the game or a lot of recorded human play [S4] | We have neither. Bots trained by direct imitation were also judged least human in one Mario study, because they made un-human errors such as running against a wall [S5]. |

**The three changes that matter most** [judgment]

1. **Sprint, and a room map with real jump arcs.** Ends most of the getting stuck and teleporting.
2. **Predicting danger instead of measuring distance.** Lets it dodge attacks that start far away.
3. **Seeing the world 0.2 to 0.4 seconds late.** One mechanism that makes everything it does look more human.

**Smallest version worth building:** phases 0 and 1 in section 8. It sprints, no longer dodges into pits or walls, knows when it or a friend is down, and pauses like a person.

---

## 2. Today's companion

### 2.1 How it works

Once per frame, `CompanionController` reads the game into one observation (`FillObs`, `Companion/CompanionController.cs:483`). `CompanionBrain.Tick` turns that into held buttons (`Shared/CompanionBrain.cs:299`). `InputInjector` feeds them to the game as real presses (`Game/InputInjector.cs:63`).

The brain has 11 states: Idle, Follow, Wander, Engage, Attack, Evade, Heal, Recover, ChangeScene, Dead, AwaitInput (`CompanionBrain.cs:5`). `Decide` checks them in a fixed order (`CompanionBrain.cs:430`):

1. finish a running recovery
2. evade, if something harmful is near
3. heal, if safe
4. fight, if there is a target within its limit
5. follow, if the player is traveling or too far away
6. wander, if the player has stood still
7. idle

It already has several good habits, and the plan keeps them:

- A random reaction delay of 0.12 to 0.32 s before a change of state, half that for urgent ones (lines 24 and 406-417).
- Hysteresis, meaning different limits for starting and stopping, so it does not flip back and forth. It starts following at 6 to 8.5 units and stops at 2.2 to 5 (lines 20-21).
- It attacks from the side of the enemy the player is not on (line 739).
- It follows the player's path, including jumps, drops and wall contact (`Shared/CompanionTrail.cs`).
- It never uses single-player saves (`CompanionController.cs:102` and `:277`).

### 2.2 Where it fails or looks wrong

| Situation | Today | Where |
|---|---|---|
| **Sprint** | Taps dash for 0.06 s. The game sprints only while dash stays held, so it never sprints. The sprint script says 17.5 units/s; it falls behind any player who sprints. | `CompanionBrain.cs:829`; hero "Sprint" script dump |
| **Gaps** | Jumps at full height when there is no floor just ahead, without checking for a landing. | `CompanionBrain.cs:819-823` |
| **Walls** | Presses jump at the wall. The better `ClimbPlanner` exists but only `hero/goto` uses it. | `CompanionBrain.cs:823`; `Game/NavigationCommands.cs:230` |
| **Routes** | None. It walks straight or follows the trail. The trail keeps 192 points at 0.1 s, about 19 s. | `CompanionTrail.cs:30-31` |
| **Abilities** | Knows dash, double jump and wall jump only. No float, harpoon, sprint jump, skills or tools. | `CompanionController.cs:512` |
| **Danger** | Checks 5 times a second whether a harmful collider is within about 1 to 3.6 units. No speed, no direction, no wind-up. | `CompanionController.cs:334` and `:647-667` |
| **Dodging** | Runs away from the danger, sometimes with a jump or dash. Does not check for walls, pits or spikes. | `CompanionBrain.cs:800-806` |
| **Choice of target** | Nearest synced enemy. No line of sight, so it can want an enemy behind a wall. | `CompanionController.cs:618-642` |
| **Boss patterns** | None. It swings on a timer, also into a counter stance. | `CompanionBrain.cs:783-797` |
| **Healing** | With no enemy near, binds as soon as one mask is missing. In a fight it needs the enemy 5 units away and low health. | `CompanionBrain.cs:523-533` |
| **Doors and upper exits** | Handles left, right and bottom exits. For upper exits and doors it waits 9 s, then teleports. | `CompanionController.cs:700-705`; `CompanionBrain.cs:575-581` |
| **Bench** | Gets up after 0.7 to 1.8 s, even if the player stays seated. | `CompanionBrain.cs:358-366` |
| **Friend down** | Ignores it. | no code |
| **Itself down** | Does not know this state. The mod marks a downed hero as dead (`BossDeathManager.Downed.cs:368`). After 8 s the companion takes that for "the game waits for Bind" and would press it up to 6 times. *Concluded from the code, not seen in a game.* | `CompanionController.cs:493`; `CompanionBrain.cs:318-332` |
| **Stuck** | Jumps toward the player, then backs off. After 3 tries it teleports. | `CompanionBrain.cs:672-684` |

The earlier trial fits this picture: it bobbed up and down for 25 s below an enemy on a ledge, and it stood exactly on the player's spot after a teleport (`scratch/manual1/findings.txt`, `USER-FEEDBACK-1.md`). Some of that has been changed since.

---

## 3. The design

### 3.1 Layers

```
 game + mod data
      |
 PERCEPTION   room map, players, enemies, dangers, own body
      |       others are seen 0.2-0.4 s late; its own body without delay
 DECISION     top-level mode -> state -> (in fights) scored action
      |       "stand at X", "attack Y from the left", "leave this area"
 MOVEMENT     route on the room map -> run, jump, dash, climb
      |       every jump and dodge is simulated before it is pressed
 INPUT        button timing, small errors, never two directions at once
      |
 InputInjector (exists)
```

**The delay belongs in perception.** Today only changes of state are delayed. Once in a state, it reacts at once. A fixed delay between seeing and acting is also how researchers limited a fighting-game bot to human speed; they gave it a prediction of the present to make up for it [S6]. We do the same: enemies are seen late, and their position is extended by their last seen speed. A person does this too. Its own body is not delayed, because players feel their own jump.

### 3.2 The state machine

```mermaid
stateDiagram-v2
    [*] --> Suspended
    Suspended --> Travel: has control
    Travel --> Hangout: player settles
    Hangout --> Travel: player leaves
    Travel --> Fight: enemy worth fighting
    Hangout --> Fight: enemy worth fighting
    Fight --> Travel: enemy dead or player leaves
    Fight --> HelpFriend: friend down and path is safe
    HelpFriend --> Fight: friend is up or too dangerous
    Fight --> Recover: low health and safe
    Travel --> Recover: low health and safe
    Recover --> Fight: healed or interrupted
    Travel --> RoomChange: player left the room
    RoomChange --> Hangout: arrived
    Travel --> Unstuck: no progress
    Unstuck --> Travel: moving again
    Fight --> Down: health gone
    Down --> Fight: revived
    Down --> Suspended: fight over
```

Two things can interrupt every mode except Suspended and Down. They are not drawn:

- **Dodge**, a reflex. It runs for a fraction of a second and then returns to the state it interrupted.
- **Loss of control** (cutscene, menu, transition). It goes to Suspended and releases all buttons.

### 3.3 All states

Priority 1 wins over 2, and so on. All times and distances are starting values **[guess]** unless they come from today's code.

| Pr. | Mode / state | What it does | Starts when | Ends when | Timers and hysteresis |
|---|---|---|---|---|---|
| 1 | **Suspended** / NoControl | Presses nothing | Paused, menu, cutscene, dialogue, transition | Control is back | Then waits 0.3-1.0 s |
| 1 | Suspended / AwaitBind | Presses Bind once (exists) | Real respawn or start of a new game, **and not down** | Control is back | 2-4 s, at most 6 tries |
| 1 | **Down** / Lying | Presses nothing | The mod says this player is down | Revived, fight won or lost | Then waits 0.5-1.0 s |
| 1 | Dead | Presses nothing | Real death | Respawned | 0.8-1.6 s |
| 2 | **Dodge** / Leave, Jump, Dash, Hold | Leaves the predicted danger area | A predicted hit within 0.6 s that it has noticed | Danger has passed | Commits for 0.2 s; one choice per attack |
| 3 | **HelpFriend** / GoTo | Goes to the downed player | A friend is down, reviving is on, it has silk for a Bind, the way is acceptable | Within 1.2 units | Decides after 0.5-1.5 s; gives up after 12 s, tries again after 4 s |
| 3 | HelpFriend / Wait | Stays near and dodges | Next to the friend, but not safe | Safe for the length of a Bind | At most 6 s, then back to the fight |
| 3 | HelpFriend / Bind | Uses Bind | Within 1.2 units and safe | Friend is up, or it was hit | After a break waits 1.5 s |
| 4 | **Recover** / MakeRoom | Moves away from the enemy | Health at or below the limit and silk for a Bind | Far enough away | At most 4 s |
| 4 | Recover / Bind | Heals | No predicted hit for the length of a Bind | Healed or hit | After a break waits 2.5 s (today's value) |
| 5 | **RoomChange** / FollowOut | Takes the same exit as the player | Player left; exit is known | New room | Starts after 0.8-2.5 s; 18 s limit (exists) |
| 5 | RoomChange / Arrive | Steps out of the doorway and looks around | Room has loaded | Clear of the doorway | 0.6-1.4 s |
| 5 | RoomChange / Lost | Waits, then uses `/tp` | Exit unknown or walking failed | Together again | 9 s (exists) |
| 6 | **Fight** / Approach | Goes to a good spot by the enemy | Enemy reachable and allowed | In reach | Holds a target at least 1.5 s |
| 6 | Fight / Spacing | Stays just outside enemy reach and watches | In a boss fight, no opening | An opening | 0.4-2 s, then takes a chance |
| 6 | Fight / Punish | Attacks 1 to 4 times | An opening, or a simple enemy | Hits used up, danger, out of reach | Number of hits fixed at the start |
| 6 | Fight / Reposition | Changes side or steps back | After Punish or being hit | In position | 0.35-0.8 s (today's value) |
| 7 | **Unstuck** / Back, OtherRoute, Teleport | Three steps, see 3.4 | No progress for 2.2 s (exists) | Moving again | Each step once, then the next |
| 8 | **Travel** / WithPlayer | Moves along with the player | Player travels and is 6-8.5 units away | 2.2-5 units away and player stops | New limits each time (exists) |
| 8 | Travel / CatchUp | Sprints | More than 14 units away for 0.7 s | Less than 7 units away | |
| 9 | **Hangout** / Stand | Stands and faces the player or something new | Player settles | Player leaves | 1.5-6 s |
| 9 | Hangout / Stroll | Walks to a nearby spot (today's Wander) | Player idle for 2.5-5.5 s | Spot reached | Pause of 1.2-4.5 s |
| 9 | Hangout / Bench | Sits while the player sits | Player sits and there is room | Player gets up | Follows after 0.5-1.5 s |
| 9 | Hangout / GiveSpace | Stands aside, presses nothing | Player talks or shops | Player is finished | At least 3 units away |

**Rules for changing state**

- A higher priority may interrupt a lower one, but not within a commitment: a jump is finished, and a Bind is broken off only for a certain hit.
- Unstuck may also interrupt Fight / Approach and HelpFriend / GoTo, although it is listed below them.
- The mode remembers its state. After a dodge it carries on with Punish or Approach instead of deciding from scratch. This is the "history state" of hierarchical machines [S1].
- Among equal states a minimum time of 1 s applies (exists as `MinDwell`).

### 3.4 What happens in each situation

- **Exploring.** It stays a few units behind or beside the player. It avoids standing in front of them, on top of them, right by a wall, or between them and an exit. Naughty Dog scored spots near the leader by exactly such rules, avoided short pointless moves, and kept their companion from running past the player [S7]. The makers of BioShock Infinite had theirs run ahead of the player instead, along a path set by designers [S8]. We have no such paths, so ours follows.
- **Falling behind.** It sprints first. If the player is far away, it takes the best route on the room map. A teleport comes last.
- **Gaps, walls, climbs.** The room map says which jump is needed. If it lacks the ability, it looks for another way; if there is none, it waits visibly at that point for 2 to 4 s and then teleports.
- **Room change.** Like today, with three additions: upper exits, a pause that varies, and a few steps into the room after arriving. For doors see the decisions in 7.6.
- **Bench.** It sits down only on a bench the player sits on, if this turns out to be safe with two players. Otherwise it stands beside it. *Whether sitting changes its respawn point or anything in the shared world must be checked first.*
- **Normal enemies.** It takes an enemy the player is not fighting, if there is one. Otherwise it attacks from the other side. It leaves the last hit to the player more often than not.
- **Boss fight.** Spacing, then Punish when there is an opening, then Reposition. See section 5.
- **Low health.** The limit depends on its character (section 6). It first makes room, then binds. It no longer binds for a single missing mask in the middle of a walk; it does that when the player rests.
- **Friend down in a boss fight.** It goes there, waits for a safe moment, and uses Bind. The mod asks for 1.8 units sideways and 1.5 units in height (`BossDeathManager.Revive.cs:26`), and the server refuses beyond 7 (`ServerBossDeathManager.Revive.cs:19`). "Revive in boss fights" is a server setting and is off by default (`ServerSettings.cs:504`). If it is off, the companion keeps fighting.
- **Friend's body in a Steel Soul world.** Reviving works differently there: Bind starts it, each further Bind needs its own press, three in total, and jump leaves (`BindShow.cs:24`, `RunManager.Binding.cs:48` and `:71`). It is refused during a boss fight. Later phase.
- **Being down itself.** Presses nothing at all until the mod says it is up.
- **Cutscene, dialogue, menu.** Presses nothing. It never confirms a dialogue, shop or menu.
- **Stuck.** Three steps: (1) let go, step back, try the same jump once more; (2) mark that link as bad and take another route; (3) teleport, if possible while out of the player's view. The authors of the bot that later won a human-likeness contest gave getting unstuck the highest priority, because being stuck is "a very bot-like behavior" [S9]. Ours ranks it lower in the table only so that it never interrupts a dodge or a heal. It also applies while approaching an enemy or going to a friend: then it interrupts that walk.

---

## 4. Finding its way

### 4.1 From a room to a map

The usual method for platform games is a graph: floors and walls are the nodes, and possible moves between them are the links. The route is then found with A*, a standard search for the cheapest path [S10, S11]. We build it from three sources.

**a) Surfaces from the terrain.** Most of this exists. `SceneMapCommands.Standable` already finds all floor segments with room for the hero (`Game/SceneMapCommands.cs:432`), and there is code for terrain shapes, one-way platforms, hazards and exits in the same file. New: walls that can be slid on. The game marks others as `NonSlider`.

**b) Links by simulation.** For each pair of nearby surfaces we simulate the possible moves and keep those that land safely:

| Link | Needs | Notes |
|---|---|---|
| Walk, step, drop | nothing | cheapest |
| Jump, running jump | nothing | several hold times |
| Sprint jump | dash | long gaps |
| Jump + air dash | dash | one air dash until landing or touching a wall |
| Wall slide and wall jump | wall jump | restores air dash and double jump [code] |
| Jump + double jump | double jump | |
| Float | cloak (`hasBrolly`) | controlled descent, updrafts |
| Harpoon | `hasHarpoonDash` | later; first only by copying the player |
| Super jump | `hasSuperJump` | later; first only by copying the player |

The game's own checks tell us what is possible right now: `CanJump`, `CanDoubleJump`, `CanDash`, `CanWallJump`, `CanFloat`, `CanHarpoonDash` (`HeroController.cs:11763-12222`). Some of these are private and need reflection. `CanDoubleJump` and `CanFloat` can also queue a wall jump as a side effect (`TryQueueWallJumpInterrupt`), so we **copy their conditions instead of calling them**.

**c) Links from the player.** Whatever the player does in front of the companion is proven to work. Each recorded jump becomes a link with its start, landing and required abilities. The winning bot in the 2012 contest replayed recorded human paths for the same reason, and its authors reported smoother movement than with their A* navigation [S9]. The links are kept per room, so the map improves the more you play.

### 4.2 Computing jumps

The rules, read from the game [code]:

- The game moves in fixed steps, 50 per second in our notes.
- While jump is held, the upward speed is set to `JUMP_SPEED` for `JUMP_STEPS` + 1 steps. After that gravity takes over (`HeroController.cs:4370`).
- Letting go early halves the upward speed, once `JUMP_STEPS_MIN` has passed (`:11235`).
- Sideways speed is set directly from the stick: there is no build-up, also not in the air (`:4294`).
- A double jump gives 1.1 times `JUMP_SPEED` for a number of steps (`:4394`).
- Falling speed is limited by `MAX_FALL_VELOCITY`.

The values live in the game's prefab, not in its code. They must be read while it runs. `JumpPhysics` already does this for the jump. **Example** with the numbers noted in our own self-test (`HarnessCli/SelfTest.cs:560`: jump speed 18.6, 8 steps, gravity 60). I calculated this table; the run speed of 9 is an assumption, and I left out `JUMP_STEPS_MIN` and the fall limit:

| Jump held | Height | Time in air | Distance at 9 units/s | At sprint speed 17.5 |
|---|---|---|---|---|
| 0.10 s | 2.5 | 0.54 s | 4.9 | 9.4 |
| 0.18 s | 4.0 | 0.70 s | 6.3 | 12.2 |
| 0.30 s | 5.3 | 0.82 s | 7.4 | 14.3 |
| 0.50 s | 6.1 | 0.94 s | 8.5 | 16.4 |

The formula in `JumpPhysics` gives 6.23 for the full jump and the note says 6.2 was seen in the game. The sprint column assumes the speed is kept for the whole jump, which must be measured.

All this goes into one class, `HeroSim`: "given this position, speed and these buttons, where is the hero after each step?" The map, the dodging and the offline tests all use it. **It must match the real game**, so phase 2 starts by recording about 30 real jumps and comparing.

### 4.3 Walking the route

- **Cost** of a link: time, plus a penalty for risk (spikes below, narrow landing), plus a large one for recent failures.
- **While moving**, it checks its position against the plan 10 times a second. In the air it corrects toward the landing spot. If it is more than 1.5 units off, it plans again from the next landing.
- **Safety margin:** it jumps 0.3 to 0.9 units before the edge. Leaving at the very last pixel is what made a famous Mario bot look inhuman [S12].
- **Moving platforms, lifts and breakable floors** are not part of the map at first. There it copies the player.

### 4.4 When there is no route

1. Direct walk on open floor (exists).
2. Route on the room map.
3. The player's recorded trail (exists, `TrailFollower`), extended from 192 to about 600 points.
4. Wait and look for 2 to 4 s; perhaps the player comes back.
5. Teleport next to the player (exists), better hidden: preferably while neither spot is in the player's view.

Naughty Dog never teleported their companion merely to keep up, because even a hint of it breaks the illusion [S7]. In our case a stuck companion ruins a test, so the fallback stays. We count its uses and aim for close to none.

`IWaypointProvider` (`Shared/CompanionTrail.cs:165`) was built as the place where a path finder can be plugged in. The new navigator implements it, so the old follower stays available as a fallback.

---

## 5. Fighting

### 5.1 What the companion can know

**A point that shapes this whole section:** an enemy's script runs only in the game of the *scene host*, usually whoever entered the room first. In all other games the visible enemy is a copy with its scripts switched off (`Entity.cs:527` and `:823`). The companion is usually not the scene host, so it cannot simply read the running script. But the mod already sends what is needed:

| Information | As scene host | Otherwise |
|---|---|---|
| Position, animation, health | the enemy itself | the copy |
| Harmful parts on or off | `DamageHero` components | synced (`DamageHeroComponent.cs`) |
| **Current script state**, such as "Charge Antic" | `ActiveStateName` | `_fsmSnapshots[i].CurrentState`, updated from the scene host (`Entity.cs:3438`). `StateOfFirstFsm` already reads it for both cases (`Entity.cs:99`) |

The companion uses only information that a player can see: the wind-up state is visible as an animation. It must not use hidden decisions, such as which attack was chosen before the wind-up begins.

### 5.2 How attacks look in the game's scripts

Attacks usually run as *wind-up, strike, recovery*. The game's word for wind-up is "Antic". In the saved dumps I could parse, there are about 50 larger scripts of enemies and bosses. All of them except one dancer have states with "Antic" in the name. [code]

**Example: Lace, second fight** (`s30b/d/pt/lace_fsm.json`) [code]

| State | What it does | Meaning for us |
|---|---|---|
| Idle | waits 0.65 s | small opening, risky |
| Distance Check | closer than 6 units: evade, combo or jump slash; farther: hop, then charge, jump slash or combo | distance influences her choice |
| Charge Antic | 0.2 s | very short warning |
| Charge | speed 70 for about 0.25 s | too fast to react to by distance |
| J Slash Antic | 0.6 s | enough time to dodge calmly |
| Counter Stance | invulnerable for 0.65 s | **do not hit** |
| Stunned | for a while | large opening |

This shows why the present method cannot work. At a speed of 70, she covers its whole warning distance of about 3 units in 0.04 s, while it checks every 0.2 s. A person does not react to the charge itself either, but to the wind-up and the hop before it.

### 5.3 Threat model

Five kinds of danger, one list, each as "this box is harmful from time A to time B":

1. **Active strikes:** harmful colliders, moved forward by their measured speed for 0.6 s.
2. **Announced strikes:** the enemy is in a wind-up state. The box and the times come from the attack book (5.4).
3. **Projectiles:** harmful objects that belong to no enemy. Same as 1.
4. **Touching the enemy.**
5. **Terrain:** spikes, acid, pits. From the room map, always active.

A danger is noticed only after the reaction delay. Until then it does not exist for the decision.

### 5.4 The attack book: learning bosses instead of writing them

For each enemy type and script state, the companion records by watching:

- how long after the start of the wind-up the first harmful part appears,
- which area it covers, relative to the enemy and its facing direction,
- how long it lasts, and how long nothing harmful follows (the opening),
- whether hits did damage during that time (counter, invulnerable).

This is saved as a small file, for example `data/attack-book.json`. **It fills itself** in every fight, also from fights in our automated tests, and also when the companion only watches.

- **First meeting:** it knows nothing except general rules: "Antic" means danger soon; keep away from the front; the strike goes the way the enemy faces. It will be hit, as a person would be.
- **Later:** more seen, better dodging. A person learns the same way, so this helps the illusion too. How much it uses can depend on its skill level.

I also tried to find strikes automatically by reading the scripts. My simple search found the strike states for some bosses (38 in Lace's script) but none for others, among them the Raging Conchfly and the Cloverstag. **Watching is therefore the main method**; reading the scripts only helps to find the wind-ups.

**Short hints by hand** are worth it only for special cases, at one to five lines per boss: never hit during this state, stay off the floor in that phase, this object is the real target, there is a safe spot here. I expect 10 to 15 bosses to need any. [guess]

### 5.5 Choosing a dodge

`HeroSim` tries about 8 options for the next 0.6 s: stay, step left or right, short or full jump, dash left or right, jump and dash. Each gets a score:

```
score = - 100 * hit predicted
        -  60 * ends over a pit, on spikes or in a doorway
        -  10 * closeness to the danger (0..1)
        -   5 * leaves no way out (wall behind, dash used up)
        +   8 * can attack afterwards
        +   3 * same direction as already moving
        +   random (0..4, less with higher skill)
```

It then picks at random among the options close to the best one, as in "dual utility" [S3].

**An ordinary dash does not protect.** The game's `CanTakeDamage` does not mention it (`HeroController.cs:12168`); only `shadowDashing` appears in `TakeDamage` (`:5893`). So the companion must dash *out of* an attack, never through it. This should be confirmed in the game.

The A* Mario bot of 2009 worked in a similar way, simulating itself and all enemies ahead for each action [S13]. It played superbly and looked like a machine, which is why the delay and the errors belong with it.

### 5.6 Attacking

- **Openings:** recovery after a strike (attack book), stun, the enemy facing the player, or an unguarded moment that has lasted a while.
- **Number of hits:** opening time divided by the attack time of the current crest, read from the game's configuration. Cautious characters take one fewer, greedy ones one more. That is where believable mistakes come from.
- **Reach:** read from the collider of the current attack instead of today's fixed 3.0 units (`CompanionBrain.cs:25`), because crests differ.
- **Direction:** up and down attacks as today. Bouncing off enemies with down attacks comes later, since it depends on the crest.
- **Teamwork:** other side than the player, not the same small enemy, and restraint with the last hit. Naughty Dog balanced their companion so that it never wins the fight for the player, while still helping visibly and stepping in at critical moments [S7]. Leaving their damage out is not an option for us, because the hits must be real for testing.
- **A setting for tests:** "how strongly does it join in", from "only survives" to "fights for real".

**An idea from the game itself.** Shakra fights beside the player in the original game. Her script picks an enemy, chooses a position left or right of it with some randomness, checks the distance there, tries again if needed, attacks, and looks for the next enemy (`s30b/d/k34/shakra-fsm.json`). Our loop has the same shape. But she teleports between positions, which a player cannot do, so only the order of steps can be reused.

---

## 6. Looking human

### 6.1 What research says

- Spectators saw **hesitation** as particularly human: standing still and breaking off actions [S12]. The analysis of the 2012 contest found the same: people stop to think now and then, bots do not. The bot built only to finish quickly was judged worst [S14].
- **Constant jumping** is the clearest giveaway: a bot that kept jumping got 0 of 60 votes as human [S13].
- People react in about **0.2 s** to something expected and about **0.4 s** when they first have to tell what it is [S15].
- Delay, small operating errors and a "confusion" when surrounded made a Mario bot look more human in a small study [S16].
- Errors must be human ones. Running against a wall is not [S5].
- Judging is hard: in one test only 22 of 60 people recognized the real human as human [S13].

### 6.2 Starting values

All values are **[guess]** unless a source is named. "Skill" goes from 0 to 1.

| What | Beginner (0.2) | Normal (0.5) | Expert (0.9) | Basis |
|---|---|---|---|---|
| Reaction to something expected | 0.30 s | 0.24 s | 0.19 s | [S15] |
| Reaction to something new | 0.50 s | 0.40 s | 0.32 s | [S15] |
| Variation of each reaction | ±25% | ±18% | ±12% | |
| Lapse (reaction doubled) | 8% | 4% | 1% | lapses: [S15] |
| Wrong dodge chosen | 20% | 10% | 3% | |
| No dodge at all | 15% | 6% | 2% | |
| Error in jump timing | ±0.07 s | ±0.04 s | ±0.02 s | |
| Error in distance | ±0.6 units | ±0.35 | ±0.15 | |
| Greed: one hit too many | 30% | 18% | 8% | |
| Heals at or below | 60% health | 45% | 35% | today: 70% to 30% |
| Fewest frames a button is held | 4 | 3 | 2 | |

- **Confusion:** with three or more dangers at once, reaction +40% and errors doubled for up to 1.5 s.
- **Idle time:** 15 to 30% of the time standing while exploring. Now and then it starts walking and breaks off. Hops for fun at most every 20 to 60 s.
- **Attention:** it reacts more slowly to things behind it, and not at all to things off its own screen.
- **Errors only where they are safe:** no timing error on jumps over spikes or pits unless the margin allows it. Falling into the same pit again and again looks broken, not human.

### 6.3 Character

Separate from skill, three settings from 0 to 1. They are rolled slightly differently for each session and then stay fixed:

- **Courage** (today's `Aggressiveness`): distance, health limit, greed.
- **Attachment:** how close it stays, how fast it follows.
- **Restlessness:** strolling, hopping, looking around.

Presets: *Careful friend*, *Normal player* (default), *Daredevil*, *Beginner*, and **Tester**: no errors, no idling, for automated tests.

### 6.4 How to judge it

1. **Numbers** compared with recordings of real players: share of time standing, jumping and sprinting; jumps per minute; changes of direction; distance to the friend; hits taken per minute. The 2012 analysis used similar measures [S14].
2. **Warning signs** counted automatically: more than 3 changes of direction in 1 s, walking against a wall for over 0.5 s, jumping on the spot, standing exactly on the player.
3. **Blind test:** 10 clips of 20 to 30 s, half with a person, half with the companion. You or friends say which is which. Clips of that length were used in the Mario contest [S13].

Our current recorder saves positions only every 0.5 s (`SSMPTestRecorder/RecorderPlugin.cs:144`). That is too coarse for the first method. The companion's own view of you, every 0.1 s, is good enough.

---

## 7. What is required

### 7.1 Code

New files in `Shared/` contain no game code, so they can be tested without the game, like today's brain.

| File | New / changed | Purpose |
|---|---|---|
| `Shared/Companion/HeroSim.cs` | new | simulates the hero's movement |
| `Shared/Companion/RoomGraph.cs`, `RoomGraphBuilder.cs`, `RouteFinder.cs` | new | map, links, A* |
| `Shared/Companion/Navigator.cs` | new | walks the route; implements `IWaypointProvider` |
| `Shared/Companion/DelayedView.cs` | new | reaction delay and prediction |
| `Shared/Companion/ThreatModel.cs`, `DodgePlanner.cs`, `AttackBook.cs` | new | section 5 |
| `Shared/Companion/Personality.cs` | new | skill and character |
| `Shared/CompanionBrain.cs` | rebuilt step by step | the hierarchical state machine |
| `Shared/CompanionTrail.cs` | changed | longer trail; turns jumps into links |
| `Shared/ClimbPlanner.cs`, `JumpPhysics.cs` | reused | wall climbs, jump values |
| `Companion/CompanionController.cs` | split | sensing, terrain, applying |
| `Game/SceneMapCommands.cs` | changed | walls; terrain spread over several frames |
| `Ssmp/SsmpBridge.cs` | changed | enemy script state, who is down, server settings |
| `HarnessCli/CompanionSelfTest.cs` | extended | tests, small simulated rooms |

`HarnessCli.csproj` includes `Shared/*.cs` but not subfolders (line 20), so a new subfolder needs a line there.

### 7.2 From the game and the mod

- **Hero values** at runtime: run, sprint, dash and fall speeds, jump steps, wall jump values, attack times and reach of the crest.
- **A list of harmful objects** kept up to date by hooks on `DamageHero` switching on and off, replacing the repeated search through the whole scene.
- **From the mod:** script state per enemy, downed players, own downed state, whether reviving is on. All of this exists in the mod. The harness reads it by reflection, as it does for other data. A small read-only access point in the mod would be more robust, but it means a change to the mod.

### 7.3 Data to collect

1. About 30 measured jumps, dashes and sprints, to check `HeroSim`.
2. Terrain of about 15 different rooms as files for offline tests. The `scene/map` command can already export it.
3. Attack book entries, from fights that run anyway.
4. Your trail while playing, as a comparison for section 6.4.

### 7.4 What can be tested without the game

Without: `HeroSim` against the recorded jumps, routes in the 15 rooms, dodging in invented situations, every change of state, 10-minute runs that check that no button stays stuck.
Only with the game: whether links really work, how it looks, enemy behavior, revive, room changes.

### 7.5 Time per frame

At 60 frames per second there are 16.7 ms per frame, and several games share one PC. Target: **at most 0.5 ms on average and 1.5 ms at the peak**. [guess, must be measured]

- Building the map is the largest part. It is spread over 1 to 2 s after entering the room, at most 1 ms per frame. Until then it uses the trail.
- Finding a route: on demand, at most twice a second.
- Dodging: 8 options × 15 steps × at most 12 dangers = 1,440 simple comparisons, only when there is danger. Negligible.
- The present searches through the scene, up to 5 times a second, disappear with the hooks.

### 7.6 Risks

| Risk | Protection |
|---|---|
| **Single-player saves** | Stays as it is: refuses to start and stops itself if the multiplayer folder is not active, checked every second. Every new command goes through the same check. |
| **Your world's progress.** It is a real character in a shared world. | It never talks, buys, picks up quests or flips switches. It avoids breakable objects where it can. Test worlds are copies. |
| **Keys left pressed or pressed in menus** | Only one place presses buttons. Everything is released on pause, menu, loss of control, error and stop (exists). New: also when it is down, and a self-test for each case. |
| **It hides multiplayer faults** by teleporting or by god mode | Both are logged and counted. "Tester" can switch teleporting off. |
| **It plays too well or too badly** | Skill setting; restraint with the last hit |
| **Game updates change values or script names** | Values are read at runtime; the attack book stores the game version |
| **The rebuild breaks what works** | Phase by phase, each with a switch back to the old behavior |

### 7.7 Your decisions

1. **What is it mainly for?** A believable teammate, or a tool that provokes faults? *Suggestion: teammate as the default, "Tester" as a preset.*
2. **How strong should it be?** *Suggestion: Normal (0.5), slightly weaker than you.*
3. **May it teleport?** *Suggestion: yes, as the last resort, hidden if possible, always counted.*
4. **May it use doors and benches?** Doors need the Up button, which can also start a conversation. *Suggestion: doors only when you just went through that very door; benches after a check.*
5. **May the mod get a small read-only access point** for the companion? *Suggestion: yes, from phase 3.*
6. **Should it learn bosses over time,** or know them from the start? *Suggestion: learn, with the book from our test runs as a base for higher skill levels.*
7. **How far should we go?** *Suggestion: decide again after phase 2, when you have played with it.*

---

## 8. Phases

Sizes are relative: S is a small, contained change; M is several connected parts; L is a large piece with a lot of trial in the game. No calendar times, because the trial part cannot be predicted well.

| Phase | Content | Finished when | Size |
|---|---|---|---|
| **0. Repairs** | Hold dash to sprint; no dodging into pits, spikes or walls; recognize being down; use `ClimbPlanner` at walls; heal later when no enemy is near; line of sight to targets | Self-tests pass. In the game: keeps up on a flat sprint; presses nothing for 60 s while down | S |
| **1. Human rhythm** | Hierarchical states, delayed view, skill and character, standing and hesitating, better spots near the player, revive in boss fights | No warning signs from 6.4 in a 10-minute run; revives in 4 of 5 calm tries | M |
| **2. Finding its way** | `HeroSim`, room map, routes, links from the player, better unstuck, upper exits | `HeroSim` within 0.3 units of the measured jumps. 15 test rooms: at least 90% of the reachable targets reached; at most 1 teleport per 20 rooms | L |
| **3. Dodging** | Harmful object list, script states, threat model, dodge choice, attack book | Against Lace: hit clearly less often in the 5th fight than in the 1st, and at least 40% less than today | L |
| **4. Fighting together** | Openings, counters, number of hits, sides, restraint, target sharing | Does not hit Lace's counter stance after it has learned it; wins an easy boss with a person in 4 of 5 tries | M |
| **5. Polish** | Hints for special bosses, float, harpoon, down-attack bounces, skills and tools, doors, benches, Steel Soul revival, blind test | In the blind test, clips of the companion are called human at least half as often as those of people | M to L, can be split |

**Order.** Phases 0 and 1 give the most for the least effort. Phase 2 before 3, because dodging needs `HeroSim`.

**Smallest version worth building:** phases 0 and 1. If you want to see something first, phase 0 alone is already noticeable, mainly through sprinting.

**Where I am least sure:** phase 2 (how well simulated jumps match the game, slopes and moving platforms) and phase 3 (how clean the learned attack areas are).

---

## 9. Sources

**Read in full or in the relevant parts**

- [S1] Dawe, Gargolinski, Dicken, Humphreys, Mark: *Behavior Selection Algorithms: An Overview*, Game AI Pro, ch. 4. http://www.gameaipro.com/GameAIPro/GameAIPro_Chapter04_Behavior_Selection_Algorithms.pdf
- [S2] *A Character Decision-Making System for FINAL FANTASY XV by Combining Behavior Trees and State Machines*, Game AI Pro 3, ch. 11. http://www.gameaipro.com/GameAIPro3/GameAIPro3_Chapter11_A_Character_Decision-Making_System_for_FINAL_FANTASY_XV_by_Combining_Behavior_Trees_and_State_Machines.pdf
- [S3] *Dual-Utility Reasoning*, Game AI Pro 2, ch. 3. http://www.gameaipro.com/GameAIPro2/GameAIPro2_Chapter03_Dual-Utility_Reasoning.pdf
- [S4] Arimura, Li, Togelius: *Stack more levels: how to get general and human-like Mario playing*, 2026 (first pages). https://arxiv.org/pdf/2611.16175
- [S5] *Imitating human playing styles in Super Mario Bros* (results and conclusions). https://www.um.edu.mt/library/oar/bitstream/123456789/29589/1/Imitating_human_playing_styles_in_Super_Mario_Bros.pdf
- [S6] Firoiu, Ju, Tenenbaum: *At Human Speed: Deep Reinforcement Learning with Action Delay*, 2018 (summary and introduction). https://arxiv.org/pdf/1810.07286
- [S7] Max Dyckhoff: *Ellie: Buddy AI in The Last of Us*, Game AI Pro 2, ch. 35. http://www.gameaipro.com/GameAIPro2/GameAIPro2_Chapter35_Ellie_Buddy_AI_in_The_Last_of_Us.pdf
- [S9] *UT^2: Human-like Behavior via Neuroevolution of Combat Behavior and Replay of Human Traces*, 2011 (relevant parts). https://nn.cs.utexas.edu/downloads/papers/schrum.cig11competition.pdf . The 2012 win: https://news.utexas.edu/2012/09/26/artificially-intelligent-game-bots-pass-the-turing-test-on-turings-centenary/ (search summary only)
- [S11] *An Integrated Framework for AI Assisted Level Design in 2D Platformers*, 2018 (section on jump paths and the platform graph). https://arxiv.org/pdf/1804.09153
- [S12] *The Mario AI Championship 2009-2012* (section 4). https://www.um.edu.mt/library/oar/bitstream/123456789/29888/1/The_Mario_AI_championship_2009-2012_2013.pdf
- [S13] Togelius, Yannakakis, Karakovskiy, Shaker: *Assessing Believability* (section on the contest). https://www.um.edu.mt/library/oar/bitstream/123456789/22848/1/Assessing_Believability.pdf
- [S14] *The Turing Test Track of the 2012 Mario AI Championship: Entries and Evaluation* (results). https://www.um.edu.mt/library/oar/bitstream/123456789/29885/1/The_turing_test_track_of_the_2012_Mario_AI_championship_entries_and_evaluation_2013.pdf
- [S15] Steve Rabin: *Agent Reaction Time: How Fast Should an AI React?*, Game AI Pro 2, ch. 5. http://www.gameaipro.com/GameAIPro2/GameAIPro2_Chapter05_Agent_Reaction_Time_How_Fast_Should_An_AI_React.pdf
- [S16] *Video Game Agents with Human-like Behavior using the Deep Q-Network and Biological Constraints*, 2023 (method and results). https://www.scitepress.org/Papers/2023/116975/116975.pdf

**Read as a summary made by a tool, or as a report about the original**

- [S8] Reports on the 2014 talk about Elizabeth in BioShock Infinite: https://game.watch.impress.co.jp/docs/news/640538.html (Japanese) and https://gameinformer.com/b/news/archive/2014/03/18/by-your-side-irrational-discusses-how-it-kept-players-connected-with-elizabeth . I did not see the talk itself.
- [S10] Surfacer, a path finding framework for 2D platform games: https://github.com/SnoringCatGames/surfacer/blob/godot3/README.md

**Further useful material**

- Tails in Sonic 2, the classic platform game companion. From the disassembled code: he works from the leader's position and buttons as recorded a short time earlier, presses his own left or right if he is too far off, jumps when the leader is higher up, and comes back by air if he has been out of sight for 300 frames. The same idea as our trail with its fallback. https://github.com/sonicretro/s2disasm (`s2.asm`, `TailsCPU_Normal`)
- *Physics-Aware A\**, 2026 (abstract only): normal A* finds many paths that cannot be jumped; taking the physics into account costs far more time, acceptable when computed ahead. Supports building the links in advance. https://sol.sbc.org.br/index.php/sbgames/article/view/45433
- *The Many Challenges of Human-Like Agents in Virtual Game Environments*, 2025 (overview, read in part). https://arxiv.org/pdf/2505.20011

**Not available or not verified**

- The GameDev.net article on platform path finding from recorded player input refused access. I know it only from a search result and do not rely on it: https://gamedev.net/tutorials/programming/artificial-intelligence/generalized-platformer-ai-pathfinding-r3924
- The MirrorBot paper, the other winner of 2012, could not be opened.
- I found no good primary source on dodging in 2D action games. Sections 5.3 to 5.5 are my own design, based on the Mario A* idea and the game's scripts.

**Open points in our own game, to be checked in phases 0 and 2**

- The hero's real run, dash and fall speeds. They are not in the code, and I found no saved measurement.
- Whether sprint speed is kept during a jump.
- Whether a dash really gives no protection.
- How long a Bind takes with each crest.
- What sitting on a bench changes for a second player.
- What the companion really does while it is down.
