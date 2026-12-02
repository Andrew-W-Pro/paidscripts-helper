# Paidscripts Helper

A free Windows app that plays your locked (`.funlock`) scripts from [paidscripts.fun](https://paidscripts.fun). You sign in once and pick your player, and your scripts then work offline for up to 30 days at a time.

**Download:** get `PaidscriptsHelper.exe` from the [latest release](https://github.com/Andrew-W-Pro/paidscripts-helper/releases/latest). It's one program, so there's nothing to install. The guide is at [paidscripts.fun/tools/helper](https://paidscripts.fun/tools/helper).

This code is public so anyone can check what the Helper does on their PC.

![The Players page](docs/pictures/helper-players.webp)

## What it does

- **Sign in.** You sign in once and this PC stays signed in for 7 to 30 days. You type a short code on paidscripts.fun while you're signed in there. Your EroScripts password never goes through the Helper or Paidscripts. Every player uses this one sign-in, so you never sign in inside a player.
- **Players.** It sets up the player you use:
  - **MultiFunPlayer** gets a plugin (`multifunplayer/Paidscripts.cs`), which the Helper puts in MultiFunPlayer's Plugins folder.
  - **XTPlayer, ScriptPlayer, Stash and others** use the **Paidscripts drive**, explained below.
  - **The Handy** can be used through online sync.
- **My scripts.** Shows your locked scripts and how long each one keeps working offline. It stays quick with thousands of scripts, and you can search and sort the list.
- **Sort files.** Puts each script and its video into folders by what Paidscripts knows about it (scripter, series, character, any tag), in the order you choose. You can have several workflows, tried in order, and an optional **Last stop** folder for files nothing else takes. You see what will happen first, and every sort can be undone, including **Put everything back where it came from**.
- **Game tools.** Sets up modded games you got on Paidscripts, with one shared copy of EDI for every game. It asks first, backs up anything it replaces, and never runs a program.
  - **Mod tools** (scripters only, under Game tools). Modders set where each of their files goes, which game versions the mod works with, and what the game needs (like .NET, the VC++ runtime or BepInEx). The settings are saved with the mod on Paidscripts. The site checks on every request that you are a scripter and that the post is yours.
- **Settings.** Your script folders, the site address, which files to fetch for multi-axis scripts, and **Help rank popular scripts** (play counts, which you can turn off).

## What it does on your PC

- Scripts are only ever unlocked **in memory**. Nothing unlocked is written to disk.
- Everything it keeps is in `%LOCALAPPDATA%\Paidscripts\player-data`. That's your sign-in pass, licenses, locked files and `settings.json`.
- **This PC's key** is sealed with Windows' own protection (DPAPI), so it's tied to your Windows account on this PC. A copy of the folder opens nothing on another PC.
- **The Paidscripts drive** (needs [WinFsp](https://winfsp.dev)) shows the video folders you add, read only. Next to each video with a locked script, it shows a normal-looking `.funscript`. That file is made in memory at the moment a player you allowed opens it. Every other program, Explorer included, gets "access denied". Script editors can't be allowed.
- **It only talks to paidscripts.fun, plus the Handy's servers if you use the Handy.** It talks to paidscripts.fun to sign in, get your licenses and files, and send play counts if you leave them on.
- If you sign this PC out on the website, or the account is banned, the Helper and the MultiFunPlayer plugin drop this PC's sign-in and ask you to sign in again. Files already here stay, but nothing opens until you do.
- Every script you get is your own secure copy. Please don't share it.

## Building it yourself

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

1. If you changed anything in `csharp/` or in `multifunplayer/PaidscriptsPlugin.part.cs`, run `py multifunplayer/build_plugin.py` first. MultiFunPlayer compiles each plugin as a single file, so the plugin is put together from the shared code.
2. Run `helper/build-helper.bat`. You can also run the `dotnet publish` line inside it, which works on Linux too.
3. The single `PaidscriptsHelper.exe` ends up in `helper/dist`.

## Folders

| Folder | What it is |
| --- | --- |
| `helper/` | The Helper app (WinForms, .NET 8). |
| `multifunplayer/` | The MultiFunPlayer plugin. `Paidscripts.cs` is generated, so edit `PaidscriptsPlugin.part.cs` instead. |
| `csharp/Paidscripts.Funlock/` | The shared code: reads locked files, checks the pass and licenses, unlocks in memory, and syncs with the site. |
| `COMPATIBILITY.md` | The rules that make sure people who own a script can always keep playing it. |

## Player makers

Want your player to open `.funlock` files natively? The format spec and a player kit are at [paidscripts.fun/tools/players](https://paidscripts.fun/tools/players).

## Licence

Copyright (c) 2026 Paidscripts. All rights reserved. You're welcome to read this code and build it to check it. Please don't publish changed copies of it.
