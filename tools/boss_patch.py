"""Hand-curated per-boss additions (session 19), shared by tools/curate_bosses.py (applied to the table before generation) and
`python3 tools/boss_patch.py` (applies them to data/bosses.json in place, idempotent).

Keys per boss id:
  prefer   -> preferSceneHost: instances or 'slot:N' whose SAVE satisfies the arena (the pair host is the scene host); the plan then only runs the boss on such a pair
  req      -> requiredFlags {PlayerData bool: value}: PERSONAL flags set on the scene host before entry (fallback when no pair host matches), reverted by boss-restore
  defeat   -> merged into defeatCriteria (noDeathEvent = the boss never gets boss_death_follow (it ends in an FSM state, isDead stays false): only that event check is skipped, end-state checks stay; controlStates = FSM end states that count as defeated, hpZeroOnOther = hp<=0 on the clone counts on the non-scene-host; damagePct = percent of max hp per hit, ~1 hit/s)
  defeat keys added in s30: deathEvents=false (no boss_death_follow event), defeatOrder (kill order: first = defeat bossName, rest = partners), partnerDyingIsDead (partner at hp<=0 and dying counts as dead), finisher/defeatFsm/endFsmMatch (see Flows/DyingPhase.cs)
  partners -> other bodies of the same fight that must also be killed (second boss entity name; boss-defeat-shared partnerName)
  notes    -> appended to notes
  world    -> worldVariant ('blackthread': boss-start sets PlayerData.blackThreadWorld before the load)
  no_arena -> {aliasOf, note}: noArena=true; gen-plan lists the boss as unplanned (never counted as passed) unless --include-no-arena
  quests   -> questEntries: quest log entries the arena/recipe changes; boss-start snapshots them (quest/snapshot), boss-restore puts them back (quest/restore)
  trigger  -> trigger: how the fight is started (documentation + the flags/quest/position involved); triggerStatus = solved | partial | unsolved
  enter    -> enterX / enterY: hero position after the scene load
  hint     -> arenaHint {x, y, source}: where heroes were OBSERVED standing in this boss's arena during a real fight (documentation + start for a later explicit arena=; NOT used by the flows: the generic arena step (Flows/Arena.cs) finds the arena itself)
  arena    -> (arenaX, arenaY, arenaMinX, arenaMaxX): BOTH heroes are placed there before the fight and checked to be inside minX..maxX (boss-start)
"""
import json, os, sys

SCENE_HOST_NOTE = ('s19: arena is gated by the SCENE HOST\'s local story flags: pc-a (slot 1 = 100% save copy) as scene host leaves it inactive ("fight not engaged"), '
                   'slot 3/4 hosts engage.')

PATCH = {
    'savagebeastfly': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE),
    'firstsinner': dict(prefer=['slot:3', 'slot:4'], req={'hasSilkBomb': False},
                        notes=SCENE_HOST_NOTE + ' Gating flag is hasSilkBomb (the 100% save has it); requiredFlags hasSilkBomb=false is the INFERRED fallback (direction not verified in game).'),
    'lace1': dict(notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save); likely the same scene-host-flag gating, not isolated (not yet re-run with a slot 3/4 host).'),
    'forebrothers': dict(notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save). An enterX=29.2/enterY=26 override (Battle Scene trigger box centre) did NOT help, so it is not used; '
                               'cause open (scene-host save flags or a different trigger/arena scene: Dock_03c is the other Battle Scene owner).',
                        partners=['Dock Guard Slasher'],
                        defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000, 'defeatOrder': ['Dock Guard Slasher', 'Dock Guard Thrower'], 'deathEvents': False,
                                'note': "s29 B4 OBSERVED: kill order Slasher FIRST, then the Thrower (defeatOrder; boss-start / hp sync stay on the Thrower = bossEntityName). The Thrower killed first goes inactive, and when the Slasher dies afterwards the scene FSM (End Pause) re-activates it (hp 30, dying false, invincible, falls and stays in 'Death Hit'), so its dead check never passed although the fight was over (defeatedDockForemen true on both). With the natural order both pass (host 68.7 s, client 97.6 s). No boss_death_follow event exists for these bodies (deathEvents false). s22: two brothers share one fight (registry type ForebrothersSignisAndGron: Dock Guard Thrower + Dock Guard Slasher); the Thrower waits in Death Hit, possibly for its partner, so both are killed (partners) with 5% of max hp hits."}),
    'groal': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000, 'controlState': 'End Battle',
                          'note': "s22: remote kill left Swamp Shaman invincible in a FSM-guarded phase: percent-of-max hits so scripted phases are not skipped; hits never land while invincible. s29 A3 OBSERVED: the full death sequence plays (Soul Roar > Death Hit > Death Steam > Blow) and Control then stays in 'End Battle' (one action: SendMessage DoEndBattle; no transitions) with hp<=0, isDead false = defeat state (controlState)."}),
    'lostlace': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000,
                             'note': 's22: remote kill left Lost Lace Boss invincible in a FSM-guarded phase: percent-of-max hits so scripted phases are not skipped; hits never land while invincible.'}),
    'widow': dict(defeat={'hpZeroOnOther': True,
                          'note': 's22: the client copy deliberately stays for the bind with hp<=0 and dying=true; on the player that is not the scene host hp<=0 counts as dead.'}),
    # --- s23 X3 findings (s23/findings.txt) ---
    'plasmifiedzango': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE + " s23 X3: needs the black-thread world (blackThreadWorld=true + scene reload); worldVariant=blackthread makes boss-start set it.", world='blackthread', trigger_status='solved',
                            trigger={'flags': {'blackThreadWorld': True}, 'sceneReload': True,
                                     'why': "Crawl_10 'Area_States' (TestGameObjectActivator): PlayerData.blackThreadWorld == true activates child 'Infected' (holds 'Blue Assistant' hp 1000) and deactivates 'Uninfected'; with the normal world the entity stays inactive (the old 'present=FAIL').",
                                     'afterEngage': "Control sits in 'Rest' (WAKE / TOOK DAMAGE -> Wake); it woke by itself when the hero walked to x=10 (entity at x=16.8)."}),
    'karmelita': dict(no_arena=dict(aliasOf='karmelita-memory', note="s27 OBSERVED (pair B, plan with --include-guesses --include-no-arena, 4 runs): Ant_Queen has NO 'Hunter Queen Boss' entity (entities count 0, battleSceneActive false, scene host true); the start step failed in 6-9 s at 'engage'. The real fight is karmelita-memory (Memory_Ant_Queen, boss 'Hunter Queen Boss', recipe CHALLENGE). This entry stays unplanned (never counted as passed); the entity name below belongs to the memory fight."),
                      notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save); not isolated (defeatedAntQueen is already set in a 100% save; the memory variant karmelita-memory passes). Not yet re-run with a slot 3/4 host.'),
    'karmelita-redmemory': dict(no_arena=dict(aliasOf='karmelita-memory', note="s27 OBSERVED (pair B, plan with --include-guesses --include-no-arena, 4 runs): Ant_Queen has NO 'Hunter Queen Boss' entity (entities count 0, battleSceneActive false, scene host true); the start step failed in 6-9 s at 'engage'. The real fight is karmelita-memory (Memory_Ant_Queen, boss 'Hunter Queen Boss', recipe CHALLENGE). This entry stays unplanned (never counted as passed); the entity name below belongs to the memory fight.")),
    'savagebeastfly-marrow': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE + " s23 X3: the 'Boss Scene' of Bone_East_08 is the SONG GOLEM arena (not a HealthManager); the beastfly arena is the additive Bone_East_08_boss_beastfly, see trigger.",
                                  quests=['Beastfly Hunt'], trigger_status='solved',
                                  trigger={'entity': 'Bone Flyer Giant', 'entityHp': 650, 'quest': {'name': 'Beastfly Hunt', 'IsAccepted': True, 'IsCompletable': False, 'IsCompleted': False}, 'flags': {'defeatedBoneFlyerGiantGolemScene': False},
                                           'sceneReload': True, 'heroAt': [82, 17.6], 'recipe': 'savagebeastfly-marrow (override dir, committed separately)',
                                           'why': "'Boss Beastfly Loader' (SceneAdditiveLoadConditional, questTests) loads the arena only while quest 'Beastfly Hunt' is accepted and neither completable nor completed; 'Beastfly States' (TestGameObjectActivator) activates child 'Active' (Bone Flyer Giant) only while defeatedBoneFlyerGiantGolemScene == false. The quest gate is decided at scene load.",
                                           'restore': "the recipe changes the quest log by reflect/call (no undo): boss-start snapshots 'Beastfly Hunt' (quests), boss-restore restores it (quest/restore)."}),
    'trobbio': dict(prefer=['slot:3', 'slot:4'], defeat={'controlState': 'Fanning', 'noDeathEvent': True, 'hpZeroOnOther': True, 'note': "s27 live (pair A, trace flow-boss-defeat-shared-20261221-151643-212): the plain Trobbio never gets isDead. At hp<=0 SSMP logs entity_die_deferred and, 0.4 s later, boss_defeat_shared defeatedTrobbio 0->1 (world) i.e. the game itself counts him defeated; his Control then plays Death Hit > Death Air/Pose/Spin > Final Pose 1/2 > Final Fireworks > Stop Stream > Collapse > 'Fanning' and STAYS there (invincible, hp<=0; 120 s). 'Fanning' (transition ENTER -> Startle Pause) is therefore the end state of the death sequence: controlState Fanning, no boss_death event, the client clone is judged by hp<=0, the defeated flag must be true on both players (required). The unstick used to send ZERO HP/STUN/ENTER there and replayed the whole death (Phase Roar > ... > Fanning again): with the end state known it sends nothing. INFERRED: that Fanning is final (not reached by any other Control state); live check: flag true on both and the clone at hp<=0 within the flag wait."}, req={'defeatedTrobbio': False, 'defeatedTormentedTrobbio': False}, trigger_status='solved',
                    trigger={'flags': {'defeatedTrobbio': False, 'defeatedTormentedTrobbio': False}, 'entities': ['Trobbio', 'Tormented Trobbio'],
                             'why': "s23 X3 (observed): with both defeated flags true scene/load engages only 'Tormented Trobbio'; with both false the existing recipes engage BOTH ('Trobbio' hp 700 invincible 'Tornado', 'Tormented Trobbio' hp 950 'Trobbio Rise'). The earlier 'not engaged' was this flag state, so the flags are requiredFlags (set on the scene host, reverted by boss-restore) and the scene-host preference is dropped (it bypassed them)."},
                    notes="s23 X3: SOLVED, no recipe change: both defeated flags must be false at the scene load (requiredFlags)."),
    'tormentedtrobbio': dict(trigger_status='solved', trigger={'flags': {'defeatedTormentedTrobbio': False}, 'entities': ['Tormented Trobbio'],
                                                               'why': "s23 X3: with defeatedTrobbio/defeatedTormentedTrobbio true (slot 3) scene/load engages Tormented Trobbio alone (hp 950, 'Trobbio Rise'); with both false both bosses engage (see trobbio)."},
                             notes="s23 X3: engages alone when defeatedTrobbio is true; both bosses engage when it is false."),
    'garmondzaza': dict(req={'garmondInLibrary': True}, enter=(75, 14), trigger_status='partial',
                        trigger={'flags': {'garmondInLibrary': True}, 'heroAt': [75, 14], 'entity': 'Garmond Fighter', 'entityHp': 460,
                                 'why': "s23 X3 (observed, NOT solved): Library_09 'Garmond Scene' is inactive until garmondInLibrary=true; with it set and the hero at (75,14) (Start Range centre x 75.05) the Control goes to 'Start Garmond' and 'Garmond Fighter' is active (fightActive) but its Control FSM sits in 'Cit NPC' (Citadel NPC dialogue state), never the fight. garmondLibrarySeen=true selects the Citadel REMEET path (so Seen/Met/Offered are no longer required). blackThreadWorld=true + garmondFinalQuestReady=false spawned no Garmond at all.",
                                 'open': "what makes the Fighter leave 'Cit NPC' (maybe the dialogue: hero/act interact on 'Citadel Library NPC', not tried). Dumps: dumps/garmond-*.json of s23."},
                        notes="s23 X3: PARTIAL trigger (garmondInLibrary + position); the fight itself is not reached."),
    # damagePct: percent of the boss max hp per hit (+1), ~1 hit/s, instead of 200-damage hits (multi-phase bosses: many small hits keep their phase logic running).
    # (the grandmothersilk entry further down carries the arena data; both used to be separate dict keys and the later one shadowed this one)
    'phantom': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000, 'controlState': 'Get Control', 'deathEvents': False, 'hpZeroOnOther': True,
                            'parry': {'state': 'Parry Ready', 'action': 'QuickCast', 'nudgeHits': 6, 'timeoutMs': 120000},
                            'note': "multi-phase: hit for 5% of max hp about once a second instead of an overkill hit. s27 live (p2 10a): after hp<=0 the end needs blocked hits (Death Control 'Ready') and a REAL parry: Control 'Parry Ready' is a 1.5 s window listening for QuickCast; the input injected within ~0.4 s -> 'Hornet Parry' -> Cross Slash -> Death Explode, defeatedPhantom true on both (fsm/send PARRY from outside arrives too late: s26). Step 'parry' (Flows/Parry.cs). s29 B5 OBSERVED (live, 4 runs): the parry works with the harness' own press; Control ends in 'Get Control' (defeatedPhantom true on both, the object stays active, hp<0, dying, never isDead) = defeat state (controlState). The old defeatState '__none__' let the parry step run its 120 s and the dying phase then hit the defeated boss, which RESTARTED the fight; a boss in its defeat state is never hit any more (parry and dying phase end at the state or the defeat flag). No boss_death_follow event exists (deathEvents false); the client clone shows hp<=0 and dying (hpZeroOnOther)."}),
    'belleater': dict(partners=['Giant Centipede Butt'],
                      defeat={'partnerDyingIsDead': True, 'note': "s29 B4/B5 OBSERVED (live): the scene FSM 'Boss Scene/Centipede Control' uses Total HP = Head + Butt (Death HP 0): the Head alone cannot finish the fight, so BOTH parts are hit (partner 'Giant Centipede Butt'; Head 699 -> -1 in 7 hits of 100, then Butt 700 -> 0). Then 'Can Die' -> Death Head ... -> 'Bell Best Appear' (end state, stays). Neither part ever gets isDead (hp<=0 and dying=true is the final state: partnerDyingIsDead); the clones on the other player show hp<=0 (hpZeroOnOther). Which part's 'Death Control' reaches 'Death Hit V2' is not stable (it stays a finisher end signal for the Head), so the fight end is judged by the scene FSM endFsmMatch/endFsmState and the defeatFsm check is skipped when endFsmMatch is set. At hp<=0 the Head needs ONE more hit inside the window Control 'Appear 3'..'Disappear 2'; hits outside it do nothing (s26 C3). No defeated flag exists."}),
    'voltvyrm': dict(defeat={'controlStates': ['Open Arena'], 'noDeathEvent': True,
                             'note': 's19: death completes through the FSM: the solo kill reached "Open Arena" and set defeatedZapCoreEnemy with isDead false. s22: isDead stays false, so no boss_death_follow can exist: only that event check is skipped (noDeathEvent); the end state "Open Arena" is still required on both players.'}),
    'captainblueblood': dict(defeat={'hpZeroOnOther': True,
                                     'note': 'session 16: hp<=0 and the Control FSM ends in "Activate Final NPC" (he becomes an NPC); he is never isDead. s19: as the non-scene-host the clone FSM is disabled and never reaches that state, so hp<=0 on the clone counts (hpZeroOnOther).'}),
    'fourthchorus': dict(notes="s27 OBSERVED (pair B): 0 entities named 'song_golem' in Bone_East_08 (that registry entry has internal_name 'Cogwork Golem', not this boss); the arena scene Bone_East_08_boss_golem was not loaded (loader condition not found; with defeatedSongGolem/encounteredSongGolem false the additive scene was _boss_golem_rest, object 'Boss Scene/Golem_rest/Golem', no HealthManager). INFERRED from SSMP's entity-registry.json: the second FourthChorus entry is base_object_name 'SG_head' (internal_name 'Song Golem', FSMs 'Phase Control', 'Receive Explosion Dmg'): bossEntityName is now 'SG_head', NOT seen live. Live check: load the arena (find the loader condition) and run `entities name=SG_head`."),
    'lostlace': dict(hint=dict(x=21, y=6.4, source='s29 findings-A2-furm-lace.txt item 3: both heroes at x~21, y 6.4 during the Tendril A Whip runs')),
    'skulltyrant': dict(hint=dict(x=39.3, y=14.6, source='s26 findings.txt item 5: hero at x 39.3, y 14.6 on the floor next to the boss (boss y 16.1) for real nail attacks')),
    'savagebeastfly-marrow': dict(defeat={'damage': 120, 'finisher': True, 'dyingWaitMs': 0, 'dyingGapMs': 1000, 'dyingHits': 60,
                                          'note': "s29 B5 OBSERVED: death is the normal HealthManager.Die and is only allowed while hasSpecialDeath is false = while the boss x is inside 70.6..91.05 (its 'FSM' killable-range toggle; the promoted-object freeze of that FSM was a mod bug, fixed in the new kit). Hits outside that range leave hp<=0 and the boss alive, so the dying phase is a finisher: one hit of 120 every 1000 ms from hp<=0 until it is dead (about 10 s, 7-10 hits when the FSM is live). Flag set by the death: defeatedBoneFlyerGiantGolemScene (boss_defeat_shared, world)."}, hint=dict(x=82, y=17.6, source='s23 findings.txt line 72: hero at (82, 17.6) after the quest/flag/reload recipe; the fight ran')),
    'grandmothersilk': dict(defeat={'damagePct': 0, 'damage': 5000, 'hits': 80, 'timeoutMs': 120000, 'finisher': True, 'dyingWaitMs': 0, 'dyingGapMs': 1500, 'dyingHits': 60, 'defeatFsm': 'Phase Control=Disappear', 'deathEvents': False, 'hpZeroOnOther': True,
                                    'note': "s29 B5 OBSERVED: every phase of 'Phase Control' (P1..P6) needs a TOOK DAMAGE hit while hp<=0 (hp is refilled per phase: AddHP 192/240/110/242/340), so small percent hits fail (the dying phase ends once hp>0 again). 5000 damage per hit keeps hp clamped at <=0 across the refills: the chain P1 > ... > P6 > Death Hit > Start Death Sequence > 'Disappear' (end state, no transitions) ran in 28 s with about one hit per phase step (finisher: a hit every 1500 ms from hp<=0 until Phase Control = Disappear). No defeated flag (ending), isDead stays false, no boss_death_follow. The end FSM is read by exact object name (match '(^|/)Silk Boss$'); the substring name 'Silk Boss' selected 'Silk Boss WebStrand (7)'."},
                            arena=(20, 133, 12, 43.5), notes="s27 OBSERVED (p2 10b): after boss-start Control waits in 'Drift F' for FINISHED, which fires only when |boss.x - hero.x| < 16 (FloatCompare X Distance < 16; boss at x 27.8, hero at the gate x 2.3 = 25.5 away; the vertical distance does not matter). With the host hero at x 20 / y 133 the FSMs cycled within 2.4 s. arenaX/arenaY (both heroes placed before the fight) = (20, 133), arenaMinX/MaxX = 27.8 -/+ 16 (12..43.5) make boss-start check that. The boss x is the one seen at start; live check: both heroes inside 12..43.5 after the placement."),
}


def apply_to_entry(b, p):
    """b = dict of a bosses.json entry (generator output form)."""
    if 'prefer' in p: b['preferSceneHost'] = p['prefer']
    if 'req' in p: b['requiredFlags'] = p['req']
    if 'partners' in p: b['partners'] = p['partners']
    if 'defeat' in p:
        dc = dict(b.get('defeatCriteria') or {})
        note = p['defeat'].get('note')
        dc.update({k: v for k, v in p['defeat'].items() if k != 'note'})
        if note: dc['note'] = note
        b['defeatCriteria'] = dc
    if 'world' in p: b['worldVariant'] = p['world']
    if 'quests' in p: b['questEntries'] = p['quests']
    if 'trigger' in p: b['trigger'] = p['trigger']
    if 'trigger_status' in p: b['triggerStatus'] = p['trigger_status']
    if 'enter' in p: b['enterX'], b['enterY'] = p['enter']
    if 'hint' in p: b['arenaHint'] = p['hint']
    if 'arena' in p: b['arenaX'], b['arenaY'], b['arenaMinX'], b['arenaMaxX'] = p['arena']
    if 'no_arena' in p:
        b['noArena'] = True
        b['aliasOf'] = p['no_arena']['aliasOf']
        b['noArenaNote'] = p['no_arena']['note']
    if 'notes' in p:
        cur = b.get('notes') or ''
        if p['notes'] not in cur: b['notes'] = (cur + ' | ' if cur else '') + p['notes']


if __name__ == '__main__':
    path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'data', 'bosses.json')
    doc = json.load(open(path))
    seen = set()
    for b in doc['bosses']:
        if b['id'] in PATCH:
            apply_to_entry(b, PATCH[b['id']]); seen.add(b['id'])
    missing = set(PATCH) - seen
    if missing: sys.exit('unknown boss ids: %s' % sorted(missing))
    doc['about'] = doc['about'].split(' s19 additions:')[0] + (' s19 additions: preferSceneHost / requiredFlags (scene host save must satisfy the arena), defeatCriteria.controlStates / hpZeroOnOther; '
                   'hand-curated in tools/boss_patch.py (applied by curate_bosses.py).')
    json.dump(doc, open(path, 'w'), indent=1, ensure_ascii=False); open(path, 'a').write('\n')
