# SSMP play test recorder

A small extra mod for our play test. It **only records**. Nobody can control your game with it: it takes no commands,
does not touch your saves or files, takes no screenshots, and changes nothing in the game. The only thing you see is one
line at the main menu: "Recording for the play test".

## Install

You need Silksong with BepInEx and SSMP already working.

1. Close the game.
2. Copy the folder `SSMPTestRecorder` from the zip into `BepInEx\plugins\`. That `BepInEx` folder is the one SSMP is in:
   in the Silksong folder, or, with a mod manager (Gale, r2modman), in that manager's profile folder ("open profile folder").
3. Start the game. The line at the main menu tells you it is on.

## While you play

Press **F8** when something looks wrong (an enemy in the wrong place, something missing, a stuck door ...). The time,
the room and the enemies around you are noted. Nothing pops up; just carry on. Tell us later what you saw if you remember.

## After you play

Close the game normally. Send us the newest file(s) from

    BepInEx\playtest-records\      (playtest-<date>-<time>-....jsonl.gz; the same BepInEx folder as above)

If the game crashed, start it once more and close it: the unfinished recording is packed then.

## What is recorded

- the multiplayer mod's technical events (what was sent and received about enemies, rooms, bosses, doors, ...)
- the room you are in, your position, health and silk, and deaths
- enemies and shared objects around you: position and hp
- the other players' in-game names and where you see them
- frames per second, memory use, network delay and traffic numbers
- error messages of the game and its mods
- your F8 marks, with the time of your PC

## What is not recorded

- chat: nothing anybody types
- your Windows user name or PC name, file paths, IP addresses, server addresses, Steam id (these are cut out of error
  messages automatically)
- screenshots, video, audio, keyboard or mouse input, your save files
- anything outside the game

You can open a recording (it is a gzip-compressed text file) and look before you send it.

## Optional: sending while you play

Off by default; nothing leaves your PC. Only if we give you an address and a token, put both into
`BepInEx\config\ssmp-test-recorder.cfg` under `[Live]`. The recording is then also sent there while you play.

## Settings

`BepInEx\config\ssmp-test-recorder.cfg` (created at the first start): `Enabled`, `MarkKey`, `MaxMegabytes`.

## Remove

Close the game and delete `BepInEx\plugins\SSMPTestRecorder`. If you like, also delete `BepInEx\playtest-records` and
`BepInEx\config\ssmp-test-recorder.cfg`.
