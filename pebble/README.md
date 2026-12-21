# Index2SP for Pebble

A watch app that shows Index2SP's timers counting down and the latest timeline entries, live.

Styled like the system apps (status bar, stock menu cells, action menu), in a light or dark
theme picked on the settings page.

- **Timers**: a ring empties as each one runs down. Select opens Pause / Resume and Cancel. A
  double buzz when one finishes.
- **Recent**: a tick or a cross for how each went. Select opens the entry with what it led to
  (`+` done, `x` failed, `~` queued).

The phone half (`src/pkjs/index.js`) holds a WebSocket to `/timeline/live` and falls back to
polling `/timeline/data` every 15 s if WebSocket isn't available or keeps failing (for example,
a proxy that won't pass it through, or an Index2SP too old to have it). Countdowns run on the
watch, so the phone only sends something when a timer or the timeline changes.

## Set up

1. Enable the **Timeline page** in the Index2SP tray and give it a password.
2. Install the app, open its settings in the Pebble phone app, and enter the address you open the
   timeline at (e.g. `https://index2sp.example.com/timeline`, or the bare address of a site that
   serves the page at its root) and the password. The app works out which it is. The password is kept in
   the phone app's storage for this app.

## Build

With the [Pebble SDK](https://developer.repebble.com/sdk/):

```
cd pebble
pebble build
pebble install --phone <phone IP>     # Developer Connection on in the Pebble app
```
