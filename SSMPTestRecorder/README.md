# SSMP play test recorder

A small extra mod for our play test. It **records**, and it has a feedback window. Nobody can control your game with it:
it takes no commands, does not touch your saves or files and takes no screenshots. What you see of it: one line at the
main menu ("Recording for the play test") and, only when you press F8, the feedback window.

## Install

You need Silksong with BepInEx and SSMP already working.

1. Close the game.
2. Copy the folder `SSMPTestRecorder` from the zip into `BepInEx\plugins\`. That `BepInEx` folder is the one SSMP is in:
   in the Silksong folder, or, with a mod manager (Gale, r2modman), in that manager's profile folder ("open profile folder").
3. Start the game. The line at the main menu tells you it is on.

## While you play

Press **F8** when something looks wrong, feels unfair, or you have an idea. The moment is noted the instant you press
the key, and a small window opens:

- Type what you noticed (up to 1000 characters). Typing nothing is fine too.
- Pick a kind if you like, by click or **Ctrl+1** to **Ctrl+4**: Something is wrong, Looks odd, Too hard or too easy, Idea.
- **Ctrl+Enter** or **Send** saves it. **Enter** alone starts a new line.
- **Esc** or **Cancel** closes the window and throws the text away. The noted moment stays.

The game is **not paused**: enemies can still hit you. While the window is open, your keyboard, mouse and controller do
nothing in the game or in the multiplayer mod (so typing never moves Hornet, pauses or opens chat). A controller is held
back too, so that a bumped stick or button does nothing by accident; you need the keyboard or mouse to close the window.
F8 does nothing while the chat or another text field is open. You can change the key in the settings (below).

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
- each F8 press: the time of your PC, the room, your position, health, silk and what Hornet is doing, nearby enemies,
  the other players and where they are, whether you are in a boss fight, down or watching, and frames per second and delay
- **what you type in the feedback window and send**, word for word, with the kind you picked and when you opened and
  sent it (text still in the window when you quit the game is saved too, marked as not sent). Only your Windows user name, PC name and IP addresses are cut out of it. Anything else you write there
  (other names, links, anything) is kept as written, so do not type things you would not want us to read.

## What is not recorded

- chat, and anything you type anywhere else than the feedback window: no other keys, mouse or controller input
- text in the feedback window that you cancel with Esc or **Cancel**
- outside that window's text: your Windows user name or PC name, file paths, IP addresses, server addresses, Steam id
  (these are cut out of error messages automatically)
- screenshots, video, audio, your save files
- anything outside the game

You can open a recording (it is a gzip-compressed text file) and look before you send it.

## Optional: sending while you play

Off by default; nothing leaves your PC. Only if we give you an address and a token, put both into
`BepInEx\config\ssmp-test-recorder.cfg` under `[Live]`. The recording, including your\nfeedback, is then also sent there while you play.

## Settings

`BepInEx\config\ssmp-test-recorder.cfg` (created at the first start): `Enabled`, `MarkKey`, `MaxMegabytes`.

## Remove

Close the game and delete `BepInEx\plugins\SSMPTestRecorder`. If you like, also delete `BepInEx\playtest-records` and
`BepInEx\config\ssmp-test-recorder.cfg`.
