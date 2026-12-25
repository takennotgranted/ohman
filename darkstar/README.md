# Darkstar helper

A small background program built from [Ohman](https://github.com/P4R1H/Ohman) (GPL-3.0-or-later): its hardware engine
without the window, tray icon, updater, benchmark and overlay. It is controlled through files by a separate desktop
panel. Made for one laptop (OMEN board 8E9A); do not expect it to suit another.

- `src\`: our own files
- `files.txt`: which of Ohman's files are used, unchanged except for the patch
- `patches\darkstar.patch`: our changes to Ohman's files, against commit 53a5beb (version 1.5.1, December 2026)
- `build-helper.cmd`: builds and tests it on GitHub's machines

Changed on 2026-12-25. Same license as Ohman; see LICENSE at the top of this repository.
