"""Hand-curated per-boss additions (session 19), shared by tools/curate_bosses.py (applied to the table before generation) and
`python3 tools/boss_patch.py` (applies them to data/bosses.json in place, idempotent).

Keys per boss id:
  prefer   -> preferSceneHost: instances or 'slot:N' whose SAVE satisfies the arena (the pair host is the scene host); the plan then only runs the boss on such a pair
  req      -> requiredFlags {PlayerData bool: value}: PERSONAL flags set on the scene host before entry (fallback when no pair host matches), reverted by boss-restore
  defeat   -> merged into defeatCriteria (noDeathEvent = the boss never gets boss_death_follow (it ends in an FSM state, isDead stays false): only that event check is skipped, end-state checks stay; controlStates = FSM end states that count as defeated, hpZeroOnOther = hp<=0 on the clone counts on the non-scene-host; damagePct = percent of max hp per hit, ~1 hit/s)
  partners -> other bodies of the same fight that must also be killed (second boss entity name; boss-defeat-shared partnerName)
  notes    -> appended to notes
"""
import json, os, sys

SCENE_HOST_NOTE = ('s19: arena is gated by the SCENE HOST\'s local story flags: pc-a (slot 1 = 100% save copy) as scene host leaves it inactive ("fight not engaged"), '
                   'slot 3/4 hosts engage.')

PATCH = {
    'plasmifiedzango': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE),
    'savagebeastfly': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE),
    'savagebeastfly-marrow': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE + ' s19 matrix: not engaged with host pc-a (same prefab/flag as savagebeastfly); not yet re-run with a slot 3/4 host.'),
    'firstsinner': dict(prefer=['slot:3', 'slot:4'], req={'hasSilkBomb': False},
                        notes=SCENE_HOST_NOTE + ' Gating flag is hasSilkBomb (the 100% save has it); requiredFlags hasSilkBomb=false is the INFERRED fallback (direction not verified in game).'),
    'trobbio': dict(prefer=['slot:3', 'slot:4'], notes=SCENE_HOST_NOTE + ' Trobbio depends on variant flags of the scene host save (exact flags not isolated).'),
    'lace1': dict(notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save); likely the same scene-host-flag gating, not isolated (not yet re-run with a slot 3/4 host).'),
    'forebrothers': dict(notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save). An enterX=29.2/enterY=26 override (Battle Scene trigger box centre) did NOT help, so it is not used; '
                               'cause open (scene-host save flags or a different trigger/arena scene: Dock_03c is the other Battle Scene owner).',
                        partners=['Dock Guard Slasher'],
                        defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000,
                                'note': 's22: two brothers share one fight (registry type ForebrothersSignisAndGron: Dock Guard Thrower + Dock Guard Slasher); the Thrower waits in Death Hit, possibly for its partner, so both are killed (partners) with 5% of max hp hits.'}),
    'groal': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000,
                          'note': 's22: remote kill left Swamp Shaman invincible in a FSM-guarded phase: percent-of-max hits so scripted phases are not skipped; hits never land while invincible.'}),
    'lostlace': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000,
                             'note': 's22: remote kill left Lost Lace Boss invincible in a FSM-guarded phase: percent-of-max hits so scripted phases are not skipped; hits never land while invincible.'}),
    'widow': dict(defeat={'hpZeroOnOther': True,
                          'note': 's22: the client copy deliberately stays for the bind with hp<=0 and dying=true; on the player that is not the scene host hp<=0 counts as dead.'}),
    'garmondzaza': dict(req={'garmondInLibrary': True, 'garmondLibrarySeen': True, 'garmondLibraryMet': True, 'garmondLibraryOffered': True}, notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save); not isolated (likely story flags of the scene host save; no defeated flag to reset). Not yet re-run with a slot 3/4 host.'),
    'karmelita': dict(notes='s19 matrix: "fight not engaged" with scene host pc-a (100% save); not isolated (defeatedAntQueen is already set in a 100% save; the memory variant karmelita-memory passes). Not yet re-run with a slot 3/4 host.'),
    # damagePct: percent of the boss max hp per hit (+1), ~1 hit/s, instead of 200-damage hits (multi-phase bosses: many small hits keep their phase logic running).
    'grandmothersilk': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000,
                                    'note': 'multi-phase: hit for 5% of max hp about once a second instead of an overkill hit.'}),
    'phantom': dict(defeat={'damagePct': 5, 'hits': 80, 'timeoutMs': 120000,
                            'note': 'multi-phase: hit for 5% of max hp about once a second instead of an overkill hit.'}),
    'voltvyrm': dict(defeat={'controlStates': ['Open Arena'], 'noDeathEvent': True,
                             'note': 's19: death completes through the FSM: the solo kill reached "Open Arena" and set defeatedZapCoreEnemy with isDead false. s22: isDead stays false, so no boss_death_follow can exist: only that event check is skipped (noDeathEvent); the end state "Open Arena" is still required on both players.'}),
    'captainblueblood': dict(defeat={'hpZeroOnOther': True,
                                     'note': 'session 16: hp<=0 and the Control FSM ends in "Activate Final NPC" (he becomes an NPC); he is never isDead. s19: as the non-scene-host the clone FSM is disabled and never reaches that state, so hp<=0 on the clone counts (hpZeroOnOther).'}),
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
