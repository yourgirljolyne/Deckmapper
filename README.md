# DeckMapper

**Remap the keys and the dial on your Corsair VANGUARD AIR 99. No iCUE required.**

![DeckMapper](docs/images/deckmapper.png)

DeckMapper is a small window with a picture of the keyboard. Click a key, pick what it should do, press **Apply to keyboard**. The settings are saved on the keyboard itself, so they keep working without DeckMapper running.

> Not affiliated with or endorsed by Corsair. The key assignment format was worked out from Corsair's own public Web Hub app. Use at your own risk.

## Why this exists: Alt + F4

Out of the box the F-row does media things and FN + F4 is F4. If you remap F4 to F4 in Web Hub, plain F4 works, but **Alt + F4 doesn't**: you're back to Alt + FN + F4, two hands.

The keyboard keeps a separate layer for each modifier: one for the key alone, one with FN, and one each with Ctrl, Alt and Shift held. Web Hub only fills in the first, so with Alt held the key falls back to its media default. DeckMapper writes the same action into the Ctrl, Alt and Shift layers too, so remapped keys behave like real keys. Keys that still have this gap get an orange corner, and **Fix them all** fixes every one at once. If you want Ctrl/Alt/Shift + a key to keep its built-in function on purpose, tick **Don't warn about Ctrl / Alt / Shift for this key** and it's left alone (that choice is saved on your PC).

## What it does

- **Main layer and FN layer.** Any key can send another key, a shortcut (record it, e.g. Ctrl + Shift + Esc), a media/app key, a mouse button, or nothing.
- **Macros.** Record what you type (with the time between keys) or build it step by step: key presses, key down / key up, waits. A macro plays once per press, or, if you pick that, runs while you hold its key and stops when you let go. The keyboard only plays keys and waits: mouse clicks, scrolling and mouse moves don't work in its macros, so DeckMapper doesn't offer them.
- **Volume dial.** Add, remove, reorder and recolour its modes (volume, scrolling, zoom, switching apps, track control, brightness), or give it custom actions for turn left, turn right and press.
- **F-keys first preset.** F1–F12 send F-keys, and FN + F7–F12 control media.
- **Key tester.** Click the strip at the bottom and press keys to see exactly what Windows receives, with a short history so repeats stand out. Alt + F4 won't close anything there.
- **Works with SignalRGB.** For clean live lighting, SignalRGB puts the keyboard in software mode, where the keyboard stops running your remaps and macros and hands them to the PC, like it does for iCUE. Tick **Background key service** and DeckMapper plays them, so you get SignalRGB's lighting and your custom keys at once. It runs without a window or tray icon, also after you close DeckMapper (start DeckMapper again to open the window), and does nothing while the keyboard runs your keys itself. **Start with Windows** starts just the service at sign-in. Pairs with the [SignalRGB plugin for the Air 99](https://github.com/yourgirljolyne/signalrgb-vanguard-air-99).
- **Works with Admiral.** [Admiral](https://github.com/yourgirljolyne/Admiral) is the one tray app for the Air 99 (now-playing card, custom keys and FN + arrow screens in software mode). While it runs, it plays your keys instead of the background key service, and DeckMapper tells it to reload them after every **Apply to keyboard**, so nothing is ever typed twice.
- **SCIMITAR mouse.** **Mouse…** opens the same kind of window for the Corsair SCIMITAR ELITE WIRELESS SE: the 12 side keys, the button behind the wheel and the one underneath. See [The SCIMITAR mouse](#the-scimitar-mouse).
- **Backups.** Before every write, the current setup is saved under `%LOCALAPPDATA%\DeckMapper\backups`. **Backups…** puts one back.

It leaves lighting, macros made in Web Hub, profiles and the screen alone. The one thing it writes in the profile is the same "changed" timestamp Web Hub writes, so the keyboard reloads its keys straight away. Assignments it doesn't understand are kept as they are.

## The SCIMITAR mouse

Plug the mouse in with its USB cable and press **Mouse…**. Click a button, pick what it should do, press **Apply to mouse**. Like the keyboard, the mouse keeps its buttons in its own memory, so they work without DeckMapper running, also wireless.

- **Its own slots only.** The mouse refuses to create new files, so every button keeps the action slot it already has and DeckMapper rewrites it. Left click can't be changed, and buttons that have no slot of their own (right click and the wheel click, out of the box) show **no slot**: give such a button any action once in iCUE and DeckMapper can change it from then on. **Default** gives a button its built-in function back without losing its slot. Nothing on the mouse is ever deleted.
- **Safe next to SignalRGB.** DeckMapper uses its own file handle, reads every file until two reads agree, and reads every write back, writing again if it doesn't match. Before every write the mouse's current setup is saved under `%LOCALAPPDATA%\DeckMapper\backups`, and **Backups…** puts one back.
- **Software mode.** With its cable plugged in, SignalRGB puts the mouse in software mode, where the mouse stops playing its stored actions (that's why forward and back only worked wireless). [Admiral](https://github.com/yourgirljolyne/Admiral) 0.3.0 and later plays them instead, and DeckMapper tells it to reload them after every **Apply to mouse**. SignalRGB also treats the button behind the wheel as DPI up; its "DPI Buttons As Macro Keys" setting stops that.

## Get it running

1. Grab `DeckMapper.exe` from [Releases](../../releases), or build it yourself (below).
2. Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) if you don't have it.
3. Plug the keyboard in with the **USB cable** and close iCUE.
4. Run `DeckMapper.exe`.

The profile needs key assignment files, which Web Hub creates the first time you remap any key. If DeckMapper says they're missing, remap one key in Web Hub once.

## Command line

```
DeckMapper dump              # print every remapped key and dial mode (read-only)
DeckMapper check             # confirm DeckMapper would write nothing for an unchanged setup (read-only)
DeckMapper restore <folder>  # put a backup back
DeckMapper import <folder>   # show how a backup's keys would go into the profile the keyboard has now (read-only)
DeckMapper import <folder> --apply  # and do it
DeckMapper mouse window      # open just the mouse window
DeckMapper mouse dump        # print every mouse button (read-only)
DeckMapper mouse check       # confirm an unchanged mouse writes nothing (read-only)
DeckMapper mouse selftest    # rewrite two mouse files with their own bytes and read them back
DeckMapper mouse restore <folder>  # put a mouse backup back
```

`import` is for when a backup no longer fits because the profile was replaced, for example after iCUE created a new one (its files then reuse the old profile's file numbers, so `restore` refuses). It copies the backup's assignments, key mappings and dial modes as they are into the new profile's slots, after checking that every action and macro file they point to is still on the keyboard. Nothing is deleted, every write is read back, and a backup of what was there goes to `%LOCALAPPDATA%\DeckMapper\backups` first.

## Build it yourself

Needs the .NET 10 SDK on Windows.

```
cd DeckMapper
dotnet publish -c Release -r win-x64 -o dist -p:PublishSingleFile=true -p:SelfContained=false
```

How it talks to the keyboard: [docs/key-assignment-protocol.md](docs/key-assignment-protocol.md).
