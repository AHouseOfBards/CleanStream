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

It can also change playback, but only when Mode is **On**, and only for the users ticked under **Only manage these
users**. With nobody ticked, it changes nothing for anyone. In **Watch only** (the default) it records what it would do
and changes nothing.

- **Fast start** (0.5, every app): Jellyfin lets FFmpeg read up to 200 seconds or 1 GB of a file before a stream
  starts. On big files with picture subtitles it reads the whole 1 GB. CleanStream cuts that to 5 seconds. In a test
  on a 4K remux, the first segment came after 1.2 seconds instead of 134. If a file won't start that way, it starts
  the normal way.
- **Step down when the connection can't keep up** (0.6, the browser and the Android TV app): the player gets lower
  bitrates under the original, from 25 down to 2.5 Mbps, and drops to one instead of freezing, then goes back up when
  the connection allows. Playback still starts on the original. The lower steps are re-encoded on the server's GPU,
  and an HDR film's steps are SDR. The original also comes in 3-second pieces instead of 6.
- **Bigger buffer in the browser** (0.4): a short drop in the connection doesn't freeze the picture. It works in
  Chrome, Edge, Firefox and the Jellyfin Android app's web player. The TV apps use their own players, so they aren't
  affected. To keep it out of one browser, open Jellyfin once with `?campground=off:cleanstream` at the end of the
  address.

## Leaving

Uninstall CleanStream under **Dashboard > Plugins**, and remove the repository link.
