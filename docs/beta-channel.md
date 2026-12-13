# Beta channel

CleanStream isn't in the Campground catalog yet. Beta versions come from their own repository link.

## Add it

1. In Jellyfin, open **Dashboard > Plugins > Repositories** and add:

   ```
   https://raw.githubusercontent.com/AHouseOfBards/CleanStream/beta/manifest.json
   ```

2. Install **CleanStream** from the catalog, then restart Jellyfin.

New beta versions show up as updates. A server running 0.2 or earlier sees 0.3 as an update to the same plugin.

## Requirements

Jellyfin 12.0 or newer.

## What a beta does

The beta records how each app asks for and plays video, finds playback problems and explains them. See
[the API](api.md) for what it records and how to read it.

From 0.4 it can also give the web player a bigger buffer, so a short drop in the connection doesn't freeze the picture.
That happens only when Mode is **On**, and only for the users ticked under **Only manage these users**. With nobody
ticked, it changes nothing for anyone. In **Watch only** (the default) it records what it would do and changes
nothing. It works in Chrome, Edge, Firefox and the Jellyfin Android app's web player. The TV apps use their own
players, so they aren't affected. To keep it out of one browser, open Jellyfin
once with `?campground=off:cleanstream` at the end of the address.

## Leaving

Uninstall CleanStream under **Dashboard > Plugins**, and remove the repository link.
