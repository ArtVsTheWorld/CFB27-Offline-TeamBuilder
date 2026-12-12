# Offline TeamBuilder 2.4.15 for Football Mod Manager

Supports College Football 27 build 4343401. The latest update was tested with Football Mod Manager (FMM) 0.1.752.

## Install or update

1. Close the game, FMM, and any MMC Mod Manager window running TeamBuilder. Unzip the TeamBuilder download.
2. Open the folder where `FootballModManager.exe` is. Open its `Plugins` folder, or create one if it’s missing.
3. In the download, open `Plugins` and copy the whole `OfflineTeamBuilder` folder into FMM’s `Plugins` folder. If Windows asks to replace files, choose **Replace**. The DLL and `plugin.json` go together in that folder.
4. Open FMM and click **Add Mods**. Pick `OfflineTeamBuilder-2.4.15.mod` and turn it on in your pack. Disable the previous version of the base TeamBuilder mod in this pack.
5. Click **Launch** in FMM. If EA shows an activation or cloud save prompt, keep FMM open while you answer it. TeamBuilder starts when the game opens the files for your modded launch.

## Using other Dynasty menu mods?

Turn them on in the same pack, then close and reopen FMM. If TeamBuilder needs a compatibility patch, it adds **Offline TeamBuilder Shared UI (Automatic)** at the top of your pack. Turn off any older TeamBuilder menu patch. Reopen FMM whenever you switch packs or change your mod order.

## Adding custom artwork?

Open `CUSTOM-ARTWORK.txt` to see where to put your PNGs and what to name them. The PDF shows what each image changes. After adding or changing images, close the game and reopen FMM to load them.

## Need help?

Press **Windows + R**, paste `%LOCALAPPDATA%\Ace\OfflineTeamBuilder`, and press **Enter**. For launch problems, share `fmm-launch.log` and `runtime.log`. For menu or artwork problems, look for `status.txt` inside `FmmSharedUi` or `FmmArtwork`.
