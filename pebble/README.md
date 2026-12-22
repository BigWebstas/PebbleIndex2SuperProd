# Index2SP for Pebble

A watch app that shows Index2SP's timers counting down and the latest timeline entries, live.

Styled like the system apps (status bar, stock menu cells, action menu), in a light or dark
theme picked on the settings page.

- **Timers**: a ring empties as each one runs down. Select opens the timer as a flip clock (the
  same cards as the Infusion Diary app), where Up or Down pauses and resumes and Select opens
  Pause / Resume and Cancel. A double buzz when one finishes.
- **Timeline**: the whole history, newest first, with a tick or a cross for how each went. Keep
  scrolling and older entries load a page at a time (the watch holds 300 at once, 40 on the
  original Pebble, and loads newer ones back in on the way up). Select opens the entry in full:
  what was said and everything it led to (`+` done, `x` failed, `~` queued), with details.

Swipes and taps work on watches with a touchscreen. The timers and newest entries are kept on the
watch, so the app opens straight onto them and catches up once the phone connects.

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

## Install

Each [release](https://github.com/BigWebstas/PebbleIndex2SuperProd/releases/latest) has the watch
app as `Index2SP-watch-<version>.pbw`. Open it on the phone with the Pebble app, or install it with
`pebble install --phone <phone IP> Index2SP-watch-<version>.pbw`.

## Build

With the [Pebble SDK](https://developer.repebble.com/sdk/):

```
cd pebble
pebble build
pebble install --phone <phone IP>     # Developer Connection on in the Pebble app
```
