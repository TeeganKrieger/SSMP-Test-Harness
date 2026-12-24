#!/usr/bin/env python3
"""Generates data/bosses.json and docs/bosses.md: the curated boss table of the boss matrix (`harness gen-plan boss-matrix`).

Usage (all inputs are optional, defaults are the workspace paths):
  curate_bosses.py [--ssmp /srv/workspace/repos/SSMP/SSMP] [--census census.json] [--scenes-dir DIR] [--summoners summoners.csv]
                   [--out data/bosses.json] [--doc docs/bosses.md]

The hand-curated part is the TABLE below (scene, additive parent, flags, entity names). Everything else is derived and re-checked on every run
from game-side data that is only READ here:
  * PlayerData class/merge/inSaveData of every flag      <- SSMP docs/design/save-field-classes.json (+ STORY_BUNDLE of classify_save_fields.py)
  * registered / BossRegistry membership of the entity   <- SSMP Resource/entity-registry.json, EntityType.cs, BossRegistry.cs
  * census confirmation of scene + boss entity           <- census2/census.json (per-scene entities, items)
  * slow / unloadable scenes                              <- scenes/slow-scenes.txt, unloadable-scenes.txt, all-scenes.txt
  * summons                                                <- census summoners.csv (spawnedType rows = spawned HealthManagers)
Confidence of the SCENE: verified-in-game | confirmed-by-census (a boss-specific entity of that scene) | inferred (flag/scene name or
additive "<parent>_boss" naming, a Battle Scene item, owner info) | guess (weak, not planned unless --include-guesses) | unknown (no scene).
Nothing is invented: unknown stays unknown and becomes a blocker in the plan's `unplanned` list.
"""
import argparse, csv, json, os, re, sys
from collections import OrderedDict, defaultdict
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import boss_patch

ap = argparse.ArgumentParser()
ap.add_argument('--ssmp', default='/srv/workspace/repos/SSMP/SSMP')
ap.add_argument('--census', default=os.path.expanduser('~/.local/state/ssmp-harness/reports/census2/census.json'))
ap.add_argument('--scenes-dir', default=os.path.expanduser('~/.local/share/ssmp-harness/scenes'))
ap.add_argument('--summoners', default='/tmp/claude-1002/s/628389691471/scratchpad/summoners.csv')
here = os.path.dirname(os.path.abspath(__file__))
root = os.path.dirname(here)
ap.add_argument('--out', default=os.path.join(root, 'data', 'bosses.json'))
ap.add_argument('--doc', default=os.path.join(root, 'docs', 'bosses.md'))
A = ap.parse_args()

# ---------------------------------------------------------------------------------------------------------------------------------
# The table. Keys: id name [dlc] scene (loaded, hero ends here; the PARENT for additive arenas) additive (the "_boss" scene that holds the arena)
# gate enterX enterY enterWalk d (defeated flags) e (encountered flags) battle (scene-data Battle Scene ids, in the ARENA scene = `data`)
# data (scene whose scene-data holds `battle`; default scene) type (EntityType) entity (bossEntityName passed to the flows) conf (scene confidence)
# fconf (flag confidence) world (normal|blackthread) pre (prerequisites) wait (ms to wait for a controllable hero: cutscenes) alt (other candidate scenes)
# defeat (per-boss defeat criteria for bosses whose death is a SEQUENCE, e.g. {'controlState': 'State name'}: the boss counts as defeated once that
# Control FSM state is reached; passed as defeatState to boss-defeat-shared; also optional waits damage/hits/timeoutMs/deathWaitMs/eventWaitMs/flagWaitMs for multi-phase bosses) slowok (verified to load although in slow-scenes.txt) summons (hand-known summons) notes kind (boss|miniboss)
# ---------------------------------------------------------------------------------------------------------------------------------
T = []
def B(**k): T.append(k)

# --- Base game: bosses ------------------------------------------------------------------------------------------------------
B(id='mossmother', name='Moss Mother', scene='Tut_03', gate='right1', enterX=40, enterY=20, enterWalk=-3, d=['defeatedMossMother'], e=['encounteredMossMother'],
  battle=['Battle Scene'], type='MossMother', entity='Mossbone Mother', conf='verified-in-game', fconf='confirmed',
  pre=['blackThreadWorld=false (Act 3 loads the Black Thread variant of Tut_03 without Moss Mother)'], slowok=True,
  summons=['MossBone Crawler Summon (Mossgrub), mid-fight (census: Weave_03 variant)'], notes='enterY=20 gives arena floor 17.6; census: Tut_03 load timed out at 60 s but boss-start works with the longer watchdog (earlier sessions).')
B(id='bellbeast', name='Bell Beast', scene='Bone_05', additive='Bone_05_boss', gate='left1', d=['defeatedBellBeast'], e=['encounteredBellBeast'],
  type='BellBeast', entity='Bone Beast', conf='inferred', fconf='confirmed', notes='arena is the additive Bone_05_boss (unloadable alone); parent Bone_05 loads (census ok, no boss entity there). Memory_Silk_Heart_BellBeast is the memory variant (excluded).')
B(id='lace1', name='Lace (first fight)', scene='Bone_East_12', gate='left1', d=['defeatedLace1'], e=['encounteredLace1'], type='Lace', entity='Lace Boss1',
  conf='confirmed-by-census', fconf='confirmed', notes='encounteredLace1Grotto / encounteredLaceBlastedBridge are earlier encounters (no fight).')
B(id='skulltyrant', name='Skull Tyrant', scene='Bone_15', gate='left1', d=['skullKingDefeated'], e=['skullKingAwake'], type='SkullTyrant', entity='Skull King',
  conf='confirmed-by-census', fconf='inferred', notes='alt kill flag skullKingKilled. Census entity hp 450 (a "Pierce Dmg Receiver" child typed SkullTyrant has 9999999 hp: match by name "Skull King").')
B(id='skulltyrant-bt', name='Skull Tyrant (Black Thread variant)', scene='Bone_15', gate='left1', d=['skullKingDefeated'], world='blackthread', type='SkullTyrant', entity='Skull King',
  conf='inferred', fconf='confirmed', pre=['blackThreadWorld=true'], notes='Act 3 variant; the scene shows Black Thread objects. | s18: Skull King object is deactivated by skullKingDefeated (not the BT flag) and defeating it in a BT world sets skullKingDefeated; reset/check that flag.')
B(id='savagebeastfly', name='Savage Beastfly', scene='Ant_19', gate='left1', d=['defeatedBoneFlyerGiant'], type='SavageBeastfly', entity='Bone Flyer Giant',
  conf='confirmed-by-census', fconf='inferred', notes='census entity hp 550 in Ant_19; the additive Bone_East_08_boss_beastfly is a second arena for the same prefab (savagebeastfly-marrow).')
B(id='savagebeastfly-marrow', name='Savage Beastfly (Bone_East_08 arena)', scene='Bone_East_08', additive='Bone_East_08_boss_beastfly', gate='left1', d=['defeatedBoneFlyerGiantGolemScene'],
  type='SavageBeastfly', entity='Bone Flyer Giant', conf='inferred', fconf='inferred', notes='additive arena; parent Bone_East_08 loads.')
B(id='boneflyergiant-golemscene', name='Savage Beastfly (golem scene)', scene='Bone_East_08', additive='Bone_East_08_boss_golem', gate='left1', d=['defeatedBoneFlyerGiantGolemScene'],
  type='SavageBeastfly', entity='Bone Flyer Giant', conf='guess', fconf='inferred', notes='flag name says the Beastfly is fought in the "golem scene"; Bone_East_08_boss_golem(_rest) could also be the Fourth Chorus arena. Needs a runtime look.')
B(id='gurr', name='Gurr the Outcast', scene='Bone_East_18b', gate='left1', d=['defeatedAntTrapper'], e=['encounteredAntTrapper'], type='GurrTheOutcast', entity='Bone Hunter Trapper',
  conf='confirmed-by-census', fconf='guess', notes='flag by name ("Trapper", Ant = hunter ants); no other PlayerData flag fits. Verify with boss-start (playerdata diff).')
B(id='karmelita', name='Skarrsinger Karmelita', scene='Ant_Queen', gate='left1', d=['defeatedAntQueen'], type='SkarrsingerKarmelita', entity='Hunter Queen Boss',
  conf='inferred', fconf='inferred', notes='"Ant Queen" = Hunter Queen (registry entity "Hunter Queen Boss"); Memory_Ant_Queen is the memory variant (excluded). Not in census entities (defeated on the census save).')
B(id='karmelita-redmemory', name='Skarrsinger Karmelita (after Red Memory)', scene='Ant_Queen', gate='left1', d=['defeatedAntQueenAfterRedMemory'], type='SkarrsingerKarmelita', entity='Hunter Queen Boss',
  conf='inferred', fconf='inferred', pre=['CompletedRedMemory'], notes='rematch flag; scene assumed to be the same arena. s20: promoted to inferred (slots 1-4 have CompletedRedMemory, so the plain karmelita entry leaves the arena empty).')
B(id='lastclaw', name='Last Claw', scene='Memory_Ant_Queen', gate='door_wakeInMemory', type='LastClaw', entity='Bone Hunter Fly Chief', conf='confirmed-by-census', fconf='unknown',
  notes='s18: entity "Bone Hunter Fly Chief" (LastClaw) found in Memory_Ant_Queen wave 4 (Boss Scene/Battle Scene/Wave 4); only active during the memory fight.')
B(id='karmelita-memory', name='Skarrsinger Karmelita (Memory_Ant_Queen)', scene='Memory_Ant_Queen', gate='door_wakeInMemory', type='SkarrsingerKarmelita', entity='Hunter Queen Boss',
  conf='verified-in-game', fconf='none', wait=60000,
  notes='s18: real fight scene found: Memory_Ant_Queen (boss "Hunter Queen Boss" starts in BG Dance; needs CHALLENGE event after hero controllable). Memory variant has no defeated flag. Also holds Bone Hunter Fly Chief = LastClaw.')
B(id='forebrothers', name='Forebrothers Signis & Gron', scene='Dock_09', alt=['Dock_08', 'Dock_03c'], gate='left1', d=['defeatedDockForemen'], e=['encounteredDockForemen'],
  battle=[], type='ForebrothersSignisAndGron', entity='Dock Guard Thrower', conf='inferred', fconf='confirmed',
  notes='Dock_08 and Dock_03c each own a Battle Scene item; Dock_09 holds ordinary Dock Guard Slasher/Thrower enemies of the same prefab (census), so the registry type is shared with them.')
B(id='sistersplinter', name='Sister Splinter', scene='Shellwood_18', gate='left1', d=['defeatedSplinterQueen'], e=['encounteredSplinterQueen'], type='SisterSplinter', entity='Splinter Queen',
  conf='confirmed-by-census', fconf='confirmed', summons=['Splinter Queen Spike x14 (census HealthManagers, hp 12)'])
B(id='seth', name='Shrine Guardian Seth', scene='Shellwood_22', gate='right1', d=['defeatedSeth'], e=['encounteredSeth'], type='ShrineGuardianSeth', entity='Seth', conf='confirmed-by-census', fconf='confirmed')
B(id='nyleth', name='Nyleth', scene='Shellwood_11b_Memory', gate='door_wakeInMemory', d=['defeatedFlowerQueen'], e=['encounteredFlowerQueen'], type='Nyleth', entity='Flower Queen Boss', conf='verified-in-game', fconf='confirmed',
  notes="s31 room/entity: findings-A/B (drivers a/nyl.py, c/ny.py). A memory without the Memory_ prefix in its map zone. The intro waits in 'Enter 2' until a hero walks out of the exit range.")
B(id='groal', name='Groal the Great', scene='Shadow_18', gate='left1', d=['DefeatedSwampShaman'], type='GroalTheGreat', entity='Swamp Shaman', conf='confirmed-by-census', fconf='confirmed',
  notes='flag starts with a capital D: no boss_defeat_shared event (SSMP matches "defeated*" case-sensitively).')
B(id='lugoli', name='Disgraced Chef Lugoli', scene='Dust_Chef', gate='left1', d=['defeatedRoachkeeperChef'], type='DisgracedChefLugoli', entity='Roachkeeper Chef (1)', conf='confirmed-by-census', fconf='confirmed',
  summons=['Roachkeeper Chef Tiny (Roachserver) (census HealthManager hp 60)'],
  notes='session 16 probe: the fighting object is "Roachkeeper Chef (1)" (exact name; "Roachkeeper Chef" is a different/summoned object).')
B(id='firstsinner', name='First Sinner', scene='Slab_10b', gate='left1', d=['defeatedFirstWeaver'], e=['encounteredFirstWeaver'], type='FirstSinner', entity='First Weaver', conf='confirmed-by-census', fconf='confirmed')
B(id='broodmother', name='Broodmother', scene='Slab_16b', gate='left1', d=['defeatedBroodMother'], type='Broodmother', entity='Slab Fly Broodmother', conf='confirmed-by-census', fconf='confirmed',
  notes='earlier curated note: Battle Scene Broodmother (not an item of the census save).')
B(id='crawfather', name='Crawfather', scene='Room_CrowCourt_02', gate='top1', d=['defeatedCrowCourt'], e=['encounteredCrowCourt'], type='Crawfather', entity='Crawfather', conf='confirmed-by-census', fconf='inferred',
  alt=['Room_CrowCourt'], notes='Room_CrowCourt (slow, load timed out) is the court room before; Room_CrowCourt_02 holds the Crawfather entity (hp 1300).')
B(id='trobbio', name='Trobbio', scene='Library_13', gate='left1', d=['defeatedTrobbio'], e=['encounteredTrobbio'], type='Trobbio', entity='Trobbio', conf='confirmed-by-census', fconf='confirmed')
B(id='tormentedtrobbio', name='Tormented Trobbio', scene='Library_13', gate='left1', d=['defeatedTormentedTrobbio'], e=['encounteredTormentedTrobbio'], type='TormentedTrobbio', entity='Tormented Trobbio',
  conf='confirmed-by-census', fconf='confirmed', pre=['defeatedTrobbio=true'], notes='second fight in the same scene (Act 3).')
B(id='garmondzaza', name='Garmond & Zaza', scene='Library_09', gate='left1', type='GarmondAndZaza', entity='Garmond Fighter', conf='confirmed-by-census', fconf='none',
  notes='no defeated flag (garmondLibraryDefeatedHornet means Garmond won). The fight runs without a flag check.')
B(id='lostgarmond', name='Lost Garmond', scene='Coral_33', gate='right1', d=['garmondBlackThreadDefeated'], world='blackthread', type='LostGarmond', entity='Garmond Black Threaded Fighter',
  conf='confirmed-by-census', fconf='confirmed', pre=['blackThreadWorld=true'])
B(id='lastjudge', name='Last Judge', scene='Coral_Judge_Arena', gate='left1', d=['defeatedLastJudge'], e=['encounteredLastJudge'], type='LastJudge', entity='Last Judge', conf='confirmed-by-census', fconf='confirmed',
  notes='act-gate / story bundle: defeatedLastJudge is all-or-nothing with the other bundle keys (merge=bundle), resetting it resets the bundle view.')
B(id='greatconchflies', name='Raging Conchfly', scene='Coral_27', gate='left1', d=['defeatedCoralDrillerSolo'], e=['encounteredCoralDrillerSolo'], type='GreatConchflies', entity='Coral Conch Driller Giant Solo',
  conf='confirmed-by-census', fconf='inferred',
  notes="s31: the SINGLE Conchfly (the game's 'Raging Conchfly'; the id is older and stays).")
B(id='ragingconchfly', name='Great Conchflies', scene='Coral_11', gate='left1', d=['defeatedCoralDrillers'], e=['encounteredCoralDrillers'], type='RagingConchfly', entity='Driller A', conf='verified-in-game', fconf='confirmed',
  notes="s31: the PAIR (the game's 'Great Conchflies'; the id is older and stays). Room/entity: findings-C kit26, census, flag map. 'Driller B' passes its damage to 'Driller A' (only hits on A count for the player who is not the scene host). Scene-data 'Driller A' False brings it back.")
B(id='voltvyrm', name='Voltvyrm', scene='Coral_29', gate='left1', d=['defeatedZapCoreEnemy'], type='Voltvyrm', entity='Zap Core Enemy', conf='confirmed-by-census', fconf='inferred')
B(id='watcher', name='Watcher at the Edge', scene='Coral_39', gate='right1', d=['defeatedGreyWarrior'], e=['wokeGreyWarrior'], type='WatcherAtTheEdge', entity='Coral Warrior Grey', conf='confirmed-by-census', fconf='inferred')
B(id='crustking', name='Crust King Khann', scene='Memory_Coral_Tower', gate='door_wakeInMemory', d=['defeatedCoralKing'], e=['encounteredCoralKing'], type='CrustKingKhann', entity='Coral King', conf='verified-in-game', fconf='confirmed',
  notes="s31 room/entity: findings-B kit25/26 and drivers b/nk/ck*.py, cf.py ('Boss Scene/Coral King'). Starts when a hero stands in the arena. Memory scene: census and flag map did not cover it.")
B(id='secondsentinel', name='Second Sentinel (Song Chevalier)', scene='Hang_07', alt=['Hang_17b'], gate='left1', d=['defeatedSongChevalierBoss'], e=['encounteredSongChevalierBoss'], type='SecondSentinel', entity='Song Knight',
  conf='confirmed-by-census', fconf='inferred', notes='"Song Knight" hp 800 in Hang_07 and Hang_17b (ambush dummies "Song Knight BattleEncounter" hp 99999 in Song_02/25/27). Needs recipes/secondsentinel.json (activates Song Reed Scene/Chevalier, then WAKE); match the entity by exact name "Song Knight", not the Grand Reeds.')
B(id='moorwing', name='Moorwing', scene='Greymoor_05', additive='Greymoor_05_boss', gate='left1', d=['defeatedVampireGnatBoss'], e=['encounteredVampireGnatBoss'], type='Moorwing', entity='Vampire Gnat',
  conf='inferred', fconf='confirmed', notes='arena is the additive Greymoor_05_boss; encounteredVampireGnat_05/_07 are pre-fight sightings. VampireGnatDefeatedBeforeCaravanArrived is caravan story.')
B(id='phantom', name='Phantom', scene='Organ_01', gate='left1', d=['defeatedPhantom'], e=['encounteredPhantom'], type='Phantom', entity='Phantom', conf='confirmed-by-census', fconf='confirmed', notes='act-gate / story bundle.')
B(id='cogworkdancers', name='Cogwork Dancers', scene='Cog_Dancers', additive='Cog_Dancers_boss', gate='left1', d=['defeatedCogworkDancers'], e=['encounteredCogworkDancers'], type='CogworkDancers', entity='Dancer A',
  conf='inferred', fconf='confirmed', notes='arena is additive Cog_Dancers_boss; Cog_Dancers is the room before. The registry types "Dancer A/B" as CogworkDancers (shared prefab name with the Clover Dancers).')
B(id='cloverdancers', name='Clover Dancers', scene='Clover_10', gate='left1', d=['defeatedCloverDancers'], e=['encounteredCloverDancers'], type='CloverDancers', entity='Dancer A',
  conf='confirmed-by-census', fconf='confirmed', notes='census: Dancer A/B hp 580 in Clover_10 are typed CogworkDancers by the registry (same prefab names), BossRegistry lists CloverDancers separately but the registry JSON has no such type.')
B(id='palestag', name='Palestag', scene='Clover_19', gate='left1', d=['defeatedWhiteCloverstag'], e=['encounteredWhiteCloverstag'], type='Palestag', entity='Cloverstag White Boss', conf='confirmed-by-census', fconf='confirmed')
B(id='plasmifiedzango', name='Plasmified Zango', scene='Crawl_10', gate='right1', type='PlasmifiedZango', entity='Blue Assistant', conf='confirmed-by-census', fconf='none', notes='no defeated flag (BlueAssistantEnemyEncountered only).')
B(id='gargantgloom', name='Gargant Gloom', scene='Abyss_02b', gate='left2', type='GargantGloom', entity='Gloom Beast', conf='confirmed-by-census', fconf='none', notes='no defeated flag.')
B(id='summonedsaviour', name='Summoned Saviour', scene='Bone_Steel_Servant', gate='right1', e=['EncounteredSummonedSaviour'], type='SummonedSaviour', entity='Abyss Mass', conf='confirmed-by-census', fconf='none', notes='no defeated flag.')
B(id='belleater', name='Bell Eater', scene='Bellway_Centipede_Arena', gate='top1', type='BellEater', entity='Giant Centipede Head', conf='confirmed-by-census', fconf='none',
  notes='session 16: bossEntityName is the Coil (hp 17500; the Head/Butt hp 700 are parts that start the fight). no defeated flag; Bellway_Centipede_additive (slow) is the additive piece, the arena scene itself loaded in the census. Head/Butt hp 400, Coil hp 10000. | s18: entity root is "Giant Centipede Head" (BellEater); "Giant Centipede Coil" is a body part that stays invincible -> engage never succeeds.')
B(id='shakra', name='Shakra', scene='Greymoor_08', gate='right1', type='Shakra', entity='Shakra', conf='verified-in-game', fconf='none', noFight="friendly duel with an NPC: needs quest 'Shakra Final Quest' completed and a yes in her talk",
  notes="s31 room: findings-B SH1-SH10 (drivers b/nk/sh*.py).")
B(id='fourthchorus', name='Fourth Chorus', scene='Bone_East_08', additive='Bone_East_08_boss_golem', gate='left1', d=['defeatedSongGolem'], e=['encounteredSongGolem'], type='FourthChorus', entity='SG_head',
  conf='guess', fconf='confirmed', notes='"song_golem" prefab not in census; Bone_East_08_boss_golem(_rest) matches "golem" but that is only a name guess. destroyedSongGolemRock is the rock the golem breaks.')
B(id='unravelled', name='The Unravelled', scene='Ward_02', additive='Ward_02_boss', gate='right1', d=['wardBossDefeated'], e=['wardBossEncountered'], type='TheUnravelled', entity='Conductor Boss',
  conf='inferred', fconf='inferred', notes='Ward boss (Ward_02_boss; Memory_Silk_Heart_WardBoss is the memory variant, excluded); registry entity "Conductor Boss". Parent Ward_02 is a slow scene (load timed out at 60 s). No defeated* prefix -> no boss_defeat_shared event.')
B(id='fatheroftheflame', name='Father of the Flame', scene='Belltown_08', gate='right1', enterX=85, enterY=12, enterWalk=-25, d=['defeatedWispPyreEffigy'], type='FatherOfTheFlame', entity='Wisp Pyre Effigy', conf='verified-in-game', fconf='confirmed',
  fsmBoss={'match': r'Boss Scene/Wisp Pyre Effigy(\(Clone\))?$', 'fsm': 'Summon Control', 'hpVar': 'HP', 'killEvent': 'FINAL BREAK'},  # no health object
  notes='Belltown_08 from the right gate (late-entry runs, 2026-12). The health sits below the entity root: match by the entity name or type.')
B(id='pinstress', name='Pinstress', scene='Peak_07', gate='top2', e=['PinstressPeakBattleAccepted'], type='Pinstress', entity='Pinstress Boss', conf='confirmed-by-census', fconf='none', notes='no defeated flag; the fight is accepted via the quest (PinstressPeakBattleOffered/Accepted).')
B(id='widow', name='Widow', scene='Belltown_Shrine', gate='top1', d=['spinnerDefeated'], e=['encounteredSpinner'], type='Widow', entity='Spinner Boss', conf='confirmed-by-census', fconf='confirmed', notes='SpinnerDefeatedTimePassed is a timer flag. No "defeated*" prefix -> no boss_defeat_shared event.')
B(id='lace2', name='Lace (Tower)', scene='Song_Tower_01', gate='right1', d=['defeatedLaceTower'], e=['encounteredLaceTower'], type='Lace', entity='Lace Boss2 New', conf='confirmed-by-census', fconf='confirmed',
  notes='act-gate / story bundle. Memory_Silk_Heart_LaceTower is the memory variant (excluded). Song_Tower_Destroyed is the Act 3 variant.')
B(id='lostlace', name='Lost Lace', scene='Abyss_Cocoon', gate='door_entry', e=['EncounteredLostLace'], type='LostLace', entity='Lost Lace Boss', conf='confirmed-by-census', fconf='none', pre=['blackThreadWorld=true (Act 3)'],
  notes='no defeated flag; EncounteredLostLace is a story-bundle key. Entity hp 1800.')
B(id='grandmothersilk', name='Grand Mother Silk', scene='Cradle_03', gate='left2', e=['encounteredSilk'], type='GrandMotherSilk', entity='Silk Boss', conf='confirmed-by-census', fconf='none',
  notes='final boss; no defeated flag (ending cutscene). encounteredSilk is a story-bundle key. Cradle_03_Destroyed is the Act 3 variant.')
B(id='bonetownboss', name='Skull Tyrant (Bonetown invasion)', scene='Bonetown', additive='Bonetown_boss', gate='left1', d=['skullKingKilled'], type='SkullTyrant', entity='Skull King', kind='miniboss', conf='verified-in-game', fconf='confirmed',
  req={'skullKingWillInvade': True},
  notes="s31: findings-A 'BONETOWN SKULL TYRANT' (starts at the bench when the invasion is ready), flag map: 'Boss Scene/Skull King' in Bonetown_boss; its death writes skullKingKilled True and skullKingWillInvade False. DefeatedBonetownBoss (flag used before s31) is written by nothing and belongs to the old encounter.")

# --- Base game: mini bosses / encounters with a defeated flag --------------------------------------------------------------------
B(id='ant02guard', name='Ant_02 guard', scene='Ant_02', gate='left1', battle=['Battle Scene'], type='Skarrgard', entity='Bone Hunter Throw', kind='miniboss', conf='verified-in-game', fconf='none',
  notes="s31 entity: census, findings-C 'ANT_02 GUARD'. ant02GuardDefeated (listed before s31) stayed False on both games after the kill and no scanned scene writes it: not a defeat flag; the arena's scene-data 'Battle Scene' turns True.")
B(id='guardboneeast25', name='Bone_East_25 guard', scene='Bone_East_25', gate='left1', d=['defeatedGuardBoneEast25'], battle=['Battle Scene'], type='Skarrgard', entity='Bone Hunter Throw', kind='miniboss', conf='verified-in-game', fconf='confirmed',
  notes="s31 entity: census, flag map, findings-C (c/g1.py). The arena starts when a hero reaches x 128.")
B(id='rockroller-bone01', name='Rock Roller (Bone_01)', scene='Bone_01', gate='top2', d=['rockRollerDefeated_bone01'], battle=['Battle Scene'], type='Flintbeetle', entity='Rock Roller', kind='miniboss', conf='confirmed-by-census', fconf='confirmed', notes="s31 entity: census (Rock Roller Scene/Rock Roller) and flag map. scene by flag name, owns a Battle Scene item.")
B(id='rockroller-bone06', name='Rock Roller (Bone_06)', scene='Bone_06', gate='left1', d=['rockRollerDefeated_bone06'], type='Flintbeetle', entity='Rock Roller', kind='miniboss', conf='verified-in-game', fconf='confirmed', notes="s31 entity: census (Rock Roller Scene/Rock Roller) and flag map. scene by flag name.")
B(id='rockroller-bone07', name='Rock Roller (Bone_07)', scene='Bone_07', gate='left1', d=['rockRollerDefeated_bone07'], type='Flintbeetle', entity='Rock Roller', kind='miniboss', conf='confirmed-by-census', fconf='confirmed', notes="s31 entity: census (Rock Roller Scene/Rock Roller) and flag map. scene by flag name.")
B(id='greymoor05jailer', name='Greymoor_05 jailer', scene='Greymoor_05', gate='left1', d=['greymoor05_killedJailer'], battle=['Slab Fly Large Cage'], type='Wardenfly', entity='Slab Fly Large Cage', kind='miniboss', conf='verified-in-game', fconf='confirmed',
  notes="s31 entity: findings-C kit26/kit33, census ('Scene Control/Slab Jailer Enemy'), flag map. It can capture a player.")
B(id='churchrhino', name='Church rhino', scene='Bone_East_10_Church', gate='left1', enterX=139, enterY=11, d=['churchRhinoKilled'], type='Rhinogrund', entity='Rhino', kind='miniboss', conf='verified-in-game', fconf='confirmed',
  req={f: False for f in ('rhinoChurchUnlocked', 'churchRhinoKilled', 'churchRhinoBlackThreadCorpse', 'rhinoRuckus', 'didRhinoRuckus', 'rhinoRampageCompleted', 'blackThreadWorld')},
  notes="s31 entity/trigger: findings-B kit26 ('appears when rhinoChurchUnlocked/churchRhinoKilled/Corpse/Ruckus False'), b/k26/rh*.py, census.")
B(id='boneeastjailer', name='Bone East jailer', scene='Bone_East_04c', gate='left1', d=['boneEastJailerKilled'], battle=['Slab Fly Large Cage'], type='Wardenfly', entity='Slab Fly Large Cage', alt=['Shadow_21'], kind='miniboss', conf='verified-in-game', fconf='confirmed',
  notes="s31 room/entity: findings-C kit26/kit33 (late join, takeover, kills), census, flag map (the flag is also referenced in Shadow_21). battleSceneIds = the enemy's scene-data bool (False brings it back). It can capture a player.")
B(id='bonegraverosarypilgrim', name='Bonegrave rosary pilgrim', scene='Bonegrave', gate='right1', d=['bonegraveRosaryPilgrimDefeated'], battle=['Rosary Pilgrim'], type='CovetousPilgrim', entity='Rosary Pilgrim', kind='miniboss', conf='verified-in-game', fconf='confirmed', world='blackthread',
  req={'bonegravePilgrimCrowdsCanReturn': False},
  notes="s31 room/entity: findings-C kit26 (act 3; flags and scene item as given here), census, flag map.")
B(id='shellwoodrosarypilgrim', name='Shellwood rosary pilgrim', scene='Shellgrave', gate='bot1', d=['defeatedShellwoodRosaryPilgrim'], battle=['Rosary Pilgrim'], type='CovetousPilgrim', entity='Rosary Pilgrim', kind='miniboss', conf='verified-in-game', fconf='confirmed',
  notes="s31 room/entity: findings-B kit17 (client alone wakes it), census, flag map. battleSceneIds = the enemy's scene-data bool.")
B(id='dicepilgrim', name='Dice pilgrim', scene='Coral_33', gate='right1', d=['dicePilgrimDefeated'], kind='miniboss', conf='verified-in-game', fconf='confirmed', noFight='dice minigame against an NPC, not a fight',
  notes="s31 room: flag map ('Dice Game/Play Point' in Coral_33 writes the flag) and the kit29 dice run.")
B(id='mossevolver', name='Moss Evolver', d=['defeatedMossEvolver'], kind='miniboss', conf='unknown', fconf='confirmed', noFight='flag with no known room or enemy',
  notes="s31: the flag map (602 scenes scanned) has no reference to the flag, census and findings none either; scene and entity left empty.")
B(id='coralbridgeguard1', name='Coral bridge guard 1', d=['defeatedCoralBridgeGuard1'], kind='miniboss', conf='unknown', fconf='confirmed', noFight='guard flag with no known room or enemy (possibly cut content)',
  notes="s31: the flag map (602 scenes scanned) has no reference to the flag, census and findings none either; scene and entity left empty.")
B(id='coralbridgeguard2', name='Coral bridge guard 2', d=['defeatedCoralBridgeGuard2'], kind='miniboss', conf='unknown', fconf='confirmed', noFight='guard flag with no known room or enemy (possibly cut content)',
  notes="s31: the flag map (602 scenes scanned) has no reference to the flag, census and findings none either; scene and entity left empty.")
B(id='zapguard1', name='Zap guard 1', d=['defeatedZapGuard1'], kind='miniboss', conf='unknown', fconf='confirmed', noFight='guard flag with no known room or enemy',
  notes="s31: the flag map (602 scenes scanned) has no reference to the flag, census and findings none either; scene and entity left empty.")
B(id='roofcrab', name='Roof crab', scene='Crawl_04', gate='left1', d=['roofCrabDefeated'], e=['roofCrabEncountered'], type='Craggler', entity='Roof Crab', kind='miniboss', conf='verified-in-game', fconf='confirmed',
  notes="s31 room/entity: findings-C kit26 by hand (c/rc*.py), census, flag map.")
B(id='roostingcrowman', name='Roosting crowman', d=['killedRoostingCrowman'], kind='miniboss', conf='unknown', fconf='confirmed', noFight='flag with no known room or enemy',
  notes="s31: the flag map (602 scenes scanned) has no reference to the flag, census and findings none either; scene and entity left empty.")

# --- DLC (Sea of Sorrow, Bay_* scenes) ------------------------------------------------------------------------------------------
B(id='captainblueblood', name='Captain Blueblood', dlc=True, scene='Bay_Treasure_Island', gate='door_memoryEnd', e=['bayPirateBossFinalEncountered'], type='BayPirateBoss', entity='Bay Pirate Boss',
  conf='confirmed-by-census', fconf='none', wait=180000, kind='boss',
  defeat={'controlState': 'Activate Final NPC', 'note': 'session 16: hp<=0 and the Control FSM ends in "Activate Final NPC" (he becomes an NPC); he is never isDead'},
  pre=['DLC final boss, island "Hatchery Rock"', 'arrival cutscene (hero noInput) before the fight: boss-start waits up to cutsceneWaitMs for a controllable hero'],
  summons=['several temporary enemies (owner info; not in the census summoner table)'],
  notes='defeat marker is the FLOAT bayPirateBossDefeated_posX (not a bool, not in SSMP save data): the matrix fights without a flag check. tavernMollusc_bluebloodDefeated is the later NPC state. Bay_Treasure_Island is in slow-scenes.txt (left an instance in EXITING_LEVEL, session 14).')
B(id='baygullhuge', name='Bay Gull Huge', dlc=True, scene='Bay_Island_Pillars', alt=['Bay_Island_Tavern'], gate='bot_sub', d=['defeatedBayGull'], type='BayGullHuge', entity='Bay Gull Huge', conf='confirmed-by-census', fconf='inferred',
  notes='census entity (hp 1000) in Bay_Island_Pillars and Bay_Island_Tavern (the gull attacks the tavern first: bayHugeGullAttackingTavern).')
B(id='baytownassault', name='Bay town assault', dlc=True, scene='Bay_01', additive='Bay_01_boss', gate='left1', d=['defeatedBayTownAssault'], kind='boss', conf='verified-in-game', type='BayPirateBoss', entity='Bay Pirate Boss', battle=['Battle Scene'], noFight='wave gauntlet (waves 0-3, then the captain)', fconf='confirmed',
  notes='additive Bay_01_boss (parent Bay_01); BayTownAssaultIsActive is the running-event flag.')
B(id='kelppiratecrew', name='Kelp pirate crew', dlc=True, scene='Bay_Cave_11', gate='left1', d=['defeatedKelpPirateCrew'], e=['encounteredKelpPirateCrew'], battle=['Battle Scene'], type='BayPirateHulkKelp', entity='Bay Pirate Hulk Kelp Variant', kind='boss', conf='confirmed-by-census', fconf='confirmed', noFight='wave gauntlet (Battle Scene, the Hulk is the last wave)',
  notes="s31 room/entity: census ('Battle Scene/Wave Final/Bay Pirate Hulk Kelp Variant', hp 1100) and flag map (BattleScene and both flags in Bay_Cave_11).")
B(id='blueangel', name='Blue Angel', dlc=True, scene='Bay_Cave_10', gate='left1', d=['defeatedBlueAngel'], e=['encounteredBlueAngel'], type='BlueAngel', entity='Blue Angel', conf='confirmed-by-census', fconf='confirmed',
  notes="s31 room/entity: census ('Boss Scene/Blue Angel', hp 1750) and flag map (both flags only in Bay_Cave_10). Start sequence not observed in a run.")
B(id='bay-island-basement', name='Blueblood Whale', dlc=True, scene='Bay_Island_Basement', additive='Bay_Island_Basement_boss', gate='left2', e=['blueWhale_encountered'], type='BlueWhale', entity='Head', kind='boss', conf='verified-in-game', fconf='none',
  req={'blueWhale_encountered': False, 'BaySubmersibleDidFirstTravel': False},
  notes="s31 identity/entity: findings-B WH/whale runs (b/nk/wh*.py) and flag map ('Boss Scene/Blue Whale Boss/Sorting Group/Head' in Bay_Island_Basement_boss); the registry knows the body as 'Head' under 'Sorting Group'. After the kill the players swim out and climb (not doable by the batch).")

# Additive "_boss" scenes of the unloadable list that no entry above explains (identity unknown).
UNMAPPED_ADDITIVE = ['Bellway_01_boss', 'Bellway_02_boss', 'Bellway_03_boss', 'Bellway_04_boss', 'Greymoor_08_boss', 'Hang_04_boss', 'Bone_East_08_boss_golem_rest']

# Area order (travel order) by scene prefix.
AREAS = [('Tut', 'Moss Grotto'), ('Bone_East', 'Marrow / Bone East'), ('Bone', 'Bone Bottom'), ('Bonetown', 'Bone Bottom'), ('Bonegrave', 'Bone Bottom'), ('Ant', "Hunter's March"),
         ('Dock', 'Deep Docks'), ('Greymoor', 'Greymoor'), ('Shellwood', 'Shellwood'), ('Wisp', 'Wisp Thicket'), ('Mosstown', 'Mosstown'), ('Dust', "Sinner's Road / Dust"),
         ('Slab', 'The Slab'), ('Peak', 'Mount Fay'), ('Belltown', 'Bellhart'), ('Bellway', 'Bellways'), ('Coral', 'Coral'), ('Crawl', 'Crawl'), ('Shadow', 'Bilewater'),
         ('Under', 'Underworks'), ('Hang', 'Hang'), ('Song', 'Citadel (Song)'), ('Library', 'Library'), ('Cog', 'Cogwork Core'), ('Clover', 'Verdania'), ('Room_CrowCourt', 'Crow Court'),
         ('Organ', 'Organ'), ('Ward', 'Whiteward'), ('Abyss', 'Abyss'), ('Cradle', 'Cradle'), ('Bay', 'Sea of Sorrow (DLC)')]
def area_of(scene):
    if not scene: return ('Unknown', 999)
    # memory arenas and rooms whose name has no area prefix sit with their area
    scene = {'Memory_Ant_Queen': 'Ant_Queen', 'Memory_Coral_Tower': 'Coral_Tower', 'Shellgrave': 'Shellwood_grave'}.get(scene, scene)
    best = None
    for i, (p, n) in enumerate(AREAS):
        if scene == p or scene.startswith(p + '_'):
            if best is None or len(p) > len(AREAS[best][0]): best = i
    return (AREAS[best][1], best) if best is not None else ('Other', 998)

# ---------------------------------------------------------------------------------------------------------------------------------
fields = {r['name']: r for r in json.load(open(f'{A.ssmp}/docs/design/save-field-classes.json'))['playerData']}
registry = json.load(open(f'{A.ssmp}/SSMP/Resource/entity-registry.json'))
reg_types = {e['type'] for e in registry}
reg_names = {e['base_object_name'] for e in registry}
enum_types = set(re.findall(r'^\s+(\w+),?\s*(?://.*)?$', open(f'{A.ssmp}/SSMP/Game/Client/Entity/EntityType.cs').read(), re.M))
src = open(f'{A.ssmp}/SSMP/Game/Client/Entity/BossRegistry.cs').read()
boss_registry = set(re.findall(r'EntityType\.(\w+)', src.split('BossTypes')[1].split(']')[0]))
cls = open(f'{A.ssmp}/docs/design/tools/classify_save_fields.py').read()
story_bundle = set(re.search(r"STORY_BUNDLE = '''(.*?)'''", cls, re.S).group(1).split())

census = json.load(open(A.census))
cscenes = census['scenes']
def read_list(path):
    out = OrderedDict()
    if not os.path.exists(path): return out
    for l in open(path):
        l = l.strip()
        if not l or l.startswith('#'): continue
        n, _, why = l.partition('#')
        out[n.strip().lstrip('?!')] = why.strip()
    return out
slow = read_list(os.path.join(root, 'scenes', 'slow-scenes.txt'))
unload = read_list(os.path.join(A.scenes_dir, 'unloadable-scenes.txt'))
allsc = read_list(os.path.join(root, 'scenes', 'all-scenes.txt'))

summ = defaultdict(lambda: {'spawned': OrderedDict(), 'prefabs': OrderedDict()})
EFFECT = re.compile(r'death|dazed|stun|chunks|explosion|splash|hit|slash|shot|bullet|wave|flash|effect|corpse|noise|steam|lava|clash|flare|msg|bomb|sickle|spike|glob|blade|sphere|parry|impact|roar|ball', re.I)
if os.path.exists(A.summoners):
    for r in csv.DictReader(open(A.summoners)):
        t = r['type']
        if r['spawnedType']: summ[t]['spawned'][f"{r['prefab']} -> {r['spawnedType']}"] = 1
        elif r['prefab'] and not EFFECT.search(r['prefab']): summ[t]['prefabs'][r['prefab']] = 1

def census_hit(scene, entity, typ):
    v = cscenes.get(scene)
    if not v or v.get('status') != 'ok': return None
    for e in v.get('entities', []):
        if (entity and e['baseName'] == entity) or (typ and e.get('type') in (typ, '?' + (entity or ''))):
            return e
    return None

out = []
for t in T:
    scene = t.get('scene')
    typ = t.get('type')
    flags = t.get('d', [])
    primary = flags[0] if flags else None
    fi = fields.get(primary) if primary else None
    for f in flags + t.get('e', []):
        if f not in fields: print(f'WARNING {t["id"]}: PlayerData field {f} unknown', file=sys.stderr)
    blockers = []
    gaps = []
    if not scene: blockers.append('scene unknown')
    else:
        if scene in slow and not t.get('slowok'): blockers.append(f'slow scene {scene}: {slow[scene]}')
        if scene in unload: blockers.append(f'{scene} is unloadable alone (additive variant)')
        if scene not in allsc and scene not in cscenes: blockers.append(f'{scene} not in all-scenes.txt / census')
    add = t.get('additive')
    conf = t.get('conf', 'unknown')
    if scene and conf == 'confirmed-by-census' and not census_hit(scene, t.get('entity'), typ):
        print(f'WARNING {t["id"]}: census does not show entity {t.get("entity")} in {scene}', file=sys.stderr)
    if typ:
        if typ in reg_types: reg = 'registered'
        elif typ in enum_types:
            reg = 'enum-only'
            gaps.append(f'EntityType.{typ} exists but has no entity-registry.json entry (entity unsynced)')
        else:
            reg = 'missing'
            gaps.append(f'EntityType {typ} does not exist')
    else:
        reg = 'no-type'
        if t.get('kind', 'boss') == 'boss': gaps.append('no EntityType assigned to this boss')
    in_br = bool(typ and typ in boss_registry)
    if typ and reg == 'registered' and t.get('entity') and t['entity'] not in reg_names:
        gaps.append(f'prefab name "{t["entity"]}" is not an entity-registry.json base_object_name (type registered under other prefab names)')
    if typ and not in_br and t.get('kind', 'boss') == 'boss': gaps.append(f'EntityType.{typ} is not in BossRegistry')
    if fi and not fi['inSaveData']: gaps.append(f'{primary} is not in SSMP save data (flag is not synced)')
    if fi and fi['class'] != 'world': gaps.append(f'{primary} class is {fi["class"]}, not world')
    shared_event = bool(primary and primary.startswith('defeated') and fi and fi['inSaveData'])
    sb = any(f in story_bundle for f in flags + t.get('e', []))
    sname = typ if typ in summ else ('?' + (t.get('entity') or '') if ('?' + (t.get('entity') or '')) in summ else None)
    spawned = list(summ[sname]['spawned']) if sname else []
    prefabs = list(summ[sname]['prefabs'])[:10] if sname else []
    area, order = area_of(scene)
    dlc = bool(t.get('dlc')) or bool(scene and scene.startswith('Bay_'))
    if conf == 'guess': blockers.append('scene is a guess (use --include-guesses to plan it)')
    entry = OrderedDict([
        ('id', t['id']), ('name', t['name']), ('kind', t.get('kind', 'boss')), ('dlc', dlc), ('area', area), ('areaOrder', order),
        ('scene', scene), ('additiveScene', add), ('dataScene', t.get('data')), ('altScenes', t.get('alt', [])), ('gate', t.get('gate') if scene else None),
        ('enterX', t.get('enterX')), ('enterY', t.get('enterY')), ('enterWalk', t.get('enterWalk')),
        ('defeatedFlags', flags), ('defeatedFlagType', fi['type'] if fi else None), ('encounteredFlags', t.get('e', [])), ('battleSceneIds', t.get('battle', [])),
        ('flagClass', fi['class'] if fi else None), ('flagMerge', fi['merge'] if fi else None), ('flagInSaveData', fi['inSaveData'] if fi else None),
        ('sharedDefeatEvent', shared_event), ('actGate', sb), ('storyBundle', sb),
        ('worldVariant', t.get('world', 'normal')), ('prerequisites', t.get('pre', [])), ('cutsceneWaitMs', t.get('wait', 60000)),
        ('entityType', typ), ('registered', reg), ('entityNameInRegistry', bool(t.get('entity') and t.get('entity') in reg_names)), ('inBossRegistry', in_br), ('bossEntityName', t.get('entity') or None),
        ('defeatCriteria', t.get('defeat')), ('exactName', True), ('summons', t.get('summons', []) + spawned), ('summonPrefabCandidates', prefabs),
        ('confidence', conf), ('flagConfidence', t.get('fconf', 'unknown')), ('slowVerified', bool(t.get('slowok'))),
        ('blockers', blockers), ('ssmpGaps', gaps), ('notes', t.get('notes', '')),
    ])
    if 'fsmBoss' in t: entry['fsmBoss'] = t['fsmBoss']  # fight-batch reads and finishes it by its FSM
    if 'req' in t: entry['requiredFlags'] = t['req']
    if 'noFight' in t: entry['noFight'] = t['noFight']  # fight-batch/late-batch skip it with this reason
    # hand-curated s19 additions (preferSceneHost, requiredFlags, defeatCriteria.controlStates/hpZeroOnOther, notes): tools/boss_patch.py
    if t['id'] in boss_patch.PATCH: boss_patch.apply_to_entry(entry, boss_patch.PATCH[t['id']])
    out.append(entry)

out.sort(key=lambda b: (b['areaOrder'], b['scene'] or '', b['id']))
covered = {b['entityType'] for b in out}
missing = sorted(boss_registry - covered)
doc = OrderedDict([
    ('about', 'Boss matrix table for `harness gen-plan boss-matrix`. GENERATED by tools/curate_bosses.py (edit the TABLE in that script, then re-run). '
              'confidence = confidence of the SCENE (verified-in-game | confirmed-by-census | inferred | guess | unknown); flagConfidence likewise for the defeated flag (none = the game has no flag). '
              'scene = the scene to load (the PARENT for additive arenas: additiveScene is the "_boss" scene that holds the fight); dataScene/battleSceneIds = scene-data Battle Scene bool to reset. '
              'bossEntityName is matched EXACTLY (case-insensitive, ignoring (Clone)): a substring would also match summons/spikes. defeatCriteria = per-boss defeat when death is a sequence (e.g. controlState). null = unknown. Docs: docs/bosses.md.'),
    ('gameBuild', '1.1.33404'),
    ('unmappedAdditiveScenes', UNMAPPED_ADDITIVE),
    ('bossRegistryTypesWithoutEntry', missing),
    ('bosses', out),
])
os.makedirs(os.path.dirname(A.out), exist_ok=True)
with open(A.out, 'w') as f:
    json.dump(doc, f, indent=1)
    f.write('\n')

# ---------------------------------------------------------------------------------------------------------------------------------
def md(s): return str(s).replace('|', '\\|').replace('\n', ' ')
L = []
L.append('# Boss matrix table\n')
L.append('Generated by `tools/curate_bosses.py` into `data/bosses.json` (edit the table in the script, re-run). Used by `harness gen-plan boss-matrix`. '
         'Inputs are only read: PlayerData field classes and registries from the SSMP repo, the census (`census2`), scene lists. Nothing from the game is committed.\n')
n = len(out); bosses = [b for b in out if b['kind'] == 'boss']
L.append(f'**{n} entries** ({len(bosses)} bosses, {n - len(bosses)} mini bosses/guards). With scene: {sum(1 for b in out if b["scene"])}; with a defeated flag: {sum(1 for b in out if b["defeatedFlags"])}; '
         f'DLC: {sum(1 for b in out if b["dlc"])}; registered (entity-registry.json): {sum(1 for b in out if b["registered"] == "registered")}; '
         f'BossRegistry types without an entry: {", ".join(missing) or "none"}.\n')
L.append('Scene confidence: `verified-in-game` > `confirmed-by-census` (a boss-specific entity was seen in that scene) > `inferred` (flag/scene naming, Battle Scene item, additive `<parent>_boss`, owner info) > `guess` (not planned unless `--include-guesses`) > `unknown`.\n')
L.append('| Boss | DLC | Area | Scene (load) | Additive arena | Defeated flag | Flag sync | Registered (EntityType) | Summons | Gate/story | Confidence (scene/flag) | Blockers / SSMP gaps |')
L.append('|---|---|---|---|---|---|---|---|---|---|---|---|')
for b in out:
    flag = ', '.join(b['defeatedFlags']) or ('none' if b['flagConfidence'] == 'none' else 'unknown')
    if b['defeatedFlagType'] and b['defeatedFlagType'] != 'bool': flag += f' ({b["defeatedFlagType"]})'
    sync = '-' if not b['defeatedFlags'] else ('world, shared event' if b['sharedDefeatEvent'] else ('world, no event' if b['flagInSaveData'] else 'NOT synced'))
    reg = f'{b["registered"]} ({b["entityType"]})' if b['entityType'] else b['registered']
    if b['inBossRegistry']: reg += ', boss'
    sm = '; '.join(b['summons'])
    story = 'act-gate (story bundle)' if b['storyBundle'] else ''
    if b['prerequisites']: story = (story + '; ' if story else '') + '; '.join(b['prerequisites'])
    bl = '; '.join(b['blockers'] + b['ssmpGaps'])
    L.append(f'| {md(b["name"])} (`{b["id"]}`) | {"yes" if b["dlc"] else ""} | {md(b["area"])} | {md(b["scene"] or "?")} | {md(b["additiveScene"] or "")} | {md(flag)} | {sync} | {md(reg)} | {md(sm)} | {md(story)} | {b["confidence"]} / {b["flagConfidence"]} | {md(bl)} |')
L.append('\n## Additive boss scenes without an owner\n')
L.append('These `_boss` scenes of the unloadable list are not explained by any entry (identity unknown; look at them with `boss-candidates` on the parent scene): ' + ', '.join(f'`{s}`' for s in UNMAPPED_ADDITIVE) + '.\n')
L.append('## How the matrix uses the table\n')
L.append('`harness gen-plan boss-matrix --pairs pc-a:pc-a-2 --slots 2,3` writes, per planned boss and killer: `boss-start` (host; server + local reset of the defeated flag and the Battle Scene bool, joiner follows into the scene; waits `cutsceneWaitMs` for a controllable hero) -> '
         '`boss-hp-sync` (boss entity on both, equal hp, a client hit shows on both) -> `boss-defeat-shared` (spawn parity for summons, death on both, `boss_defeat_shared` when `sharedDefeatEvent`, defeated flag true on the joiner) -> `boss-restore` (always). '
         'Bosses are ordered by area (`areaOrder`) so a pair stays in one region. Never slot 1 and never the default saves: slots must be 2-4 (copies in the multiplayer save folder).\n')
L.append('Not planned (listed under `unplanned` with the reason): scene unknown, slow scene (unless `slowVerified` or `--include-slow`), unloadable scene without a parent, `guess` confidence (unless `--include-guesses`).\n')
os.makedirs(os.path.dirname(A.doc), exist_ok=True)
open(A.doc, 'w').write('\n'.join(L) + '\n')

print(f'{n} entries; scene {sum(1 for b in out if b["scene"])}; flag {sum(1 for b in out if b["defeatedFlags"])}; registered {sum(1 for b in out if b["registered"] == "registered")}; '
      f'blocked {sum(1 for b in out if b["blockers"])}; missing registry types: {missing}')
