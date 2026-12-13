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

The beta records how each app asks for and plays video, finds playback problems and explains them. It doesn't change
how anything plays. See [the API](api.md) for what it records and how to read it.

## Leaving

Uninstall CleanStream under **Dashboard > Plugins**, and remove the repository link.
