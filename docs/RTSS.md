# RTSS FPS source (Games widget)

The **Games** widget can read live FPS directly from **RivaTuner Statistics Server (RTSS)** shared memory on Windows
(`RTSSSharedMemoryV2`). The PhoneBox Games Tab collector push remains the default source; RTSS is an optional second
source for measuring specific stretches of gameplay.

The agent opens RTSS shared memory **read-only** and only while the panel is actively reading state and an enabled page
has a **Games** widget set to **RivaTuner Statistics Server (Windows, read-only)**. It never starts, launches, injects
into, or modifies RTSS. The session lives in the agent's memory only and is never written to disk.

## Prerequisites

- **Windows** PC running the PhoneBox agent.
- **RivaTuner Statistics Server (RTSS)** installed and running (for example standalone or bundled with MSI Afterburner).
- No extra collector executable is required.

## Configuration

1. Open PhoneBox Settings (`http://127.0.0.1:8765/settings/`).
2. Add the **Games** widget to an enabled page (or select your existing **Games** widget).
3. In the widget options, change **FPS source** from `PhoneBox Games Tab collector (push)` to
   **RivaTuner Statistics Server (Windows, read-only)** (`source: "rtss"`).
4. Click **Save**.

Settings also shows the active **Games FPS source** and live RTSS status under the hardware sensor section (Windows only).

## What it displays

- **Live FPS** and **frame time (`ms`)** of the active drawing process.
- **Rolling 60-second FPS chart** (full-width area line with average and max dashed lines).
- **Session stats** (measured stretches only): **AVG**, **1% low**, **0.1% low**, and **MAX**.
- **Status pills:** `RTSS`, active game executable name (when present), session state (`Idle`, `Measuring`, or `Paused`),
  and elapsed measured timer.
- **Optional hardware column:** GPU, CPU, and memory meters (when **Computer hardware** is enabled in the widget options).
- **Narrow / phone screens (`max-width: 740px`):** Compact **Session** and **PC** tabs switch between the FPS view and
  hardware meters.

## Controls

- **Measure** — starts (or resumes) recording FPS samples into the session stats and elapsed timer.
- **Pause** — available while `Measuring`. Stops recording into the stats and timer and freezes the 60-second chart,
  keeping everything accumulated so you can resume later with **Measure** without including pause time, menus, or
  loading screens. (Live FPS continues updating while a game is drawing.)
- **New** — clears measured samples, `AVG`, `1% low`, `0.1% low`, `MAX`, elapsed timer, and the 60-second chart history,
  and sets the state back to `Idle` while keeping the active game label.

`AVG`, `1% low`, `0.1% low`, `MAX`, and the elapsed timer **only** accumulate while the state is `Measuring` — never
while `Idle` or `Paused`. The live FPS readout and 60-second chart continue updating while `Idle` and freeze while
`Paused`.

> **About 1% low and 0.1% low:** These values are calculated from **one FPS reading per second** (the slowest seconds
> in your measured stretches), not the slowest individual frames that some frame-capture tools show. Duplicate readings
> with the same RTSS `dwTime1` timestamp are skipped so a stalled counter is never counted twice.

## Session retention and resets

- **Game stopped drawing** (`game_not_detected`: a loading screen, Alt+Tab, a hang; the entry's `dwTime1` is more than
  about 2 seconds behind the Windows tick clock, and the game's process still runs): live `fps` / `frameTimeMs` clear and
  nothing is added. The state stays as it was, so `Measuring` goes on by itself once the game draws again. The game's
  label is kept, so stats are never paired with a different, non-drawing process.
- **Game closed** (its process ended, also when RTSS keeps its old entry) **or RTSS stopped** (`no_game`, `not_running`,
  `not_installed`): the same, and `Measuring` ends (`Idle`).
- In both cases `AVG`, `1% low`, `0.1% low`, `MAX`, `samples`, `measuredSec` and the 60-second chart stay, so you can
  still read the result.
- **Switched to a different actively drawing game/process (`Ok`):** clears the previous game's session values before
  recording the new game.
- **Manual New button:** clears measured samples, `AVG`, `1% low`, `0.1% low`, `MAX`, elapsed timer, and the 60-second
  chart history, and sets the state back to `Idle` while keeping the active game label.

## Troubleshooting

| Status | Message | What to do |
|---|---|---|
| `not_installed` | `RTSS not installed` | Install RivaTuner Statistics Server on the Windows PC (or confirm it is in a standard Program Files folder / uninstall registry entry). |
| `not_running` | `RTSS not running` | Start RTSS so it creates `RTSSSharedMemoryV2`. |
| `no_game` | `No game` | Launch a game; RTSS reports `no_game` when no active process entry is present. |
| `game_not_detected` | `Game not detected` | The game runs but draws nothing now (a loading screen, Alt+Tab), or RTSS lists a process without a frame timing window yet (a launcher or splash screen). |

- **Stats (`AVG`, `1% low`, `0.1% low`, `MAX`) show `—`:** click **Measure** to begin recording a stretch. Live FPS shows
  even while `Idle`, but averages and lows stay blank until at least one sample is recorded while `Measuring`.
- **Settings shows `Games Tab collector` instead of `RTSS`:** make sure the **Games** widget is on an enabled page, its
  **FPS source** is set to RTSS, and you clicked **Save**.

## API reference

When an enabled page has a **Games** widget configured with `source: "rtss"`:

- `GET /api/state` includes the in-memory `rtss` snapshot (`status`, `message`, `state`, `fps`, `frameTimeMs`, `avg`,
  `low1`, `low01`, `max`, `app`, `processId`, `samples`, `measuredSec`, `hist`, `updatedAt`).
- `GET /api/info` includes `fps` (`{ source, rtss }`, where `source` is `"rtss"` or `"collector"`).
- `POST /api/games/rtss/measure` — start or resume measuring; returns the updated `rtss` snapshot (`404` when RTSS is disabled).
- `POST /api/games/rtss/pause` — pause measuring; returns the updated `rtss` snapshot (`404` when RTSS is disabled).
- `POST /api/games/rtss/new` — reset the session to `idle`; returns the updated `rtss` snapshot (`404` when RTSS is disabled).
