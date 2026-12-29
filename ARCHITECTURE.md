# ViceBladeSync Architecture & Desired Behaviour

ViceBladeSync is a Jellyfin server plugin that keeps heterogeneous clients (Jellyfin Web in Chrome, WebOS TVs,
Android TV, mobile) in lock-step by acting as a remote controller through `ISessionManager`.

## 1. Core principle: the LAST user-initiated transport change wins and is cascaded

There is one authoritative **group clock** per room (`SyncGroup`: anchor position, anchor time, paused flag).
Every client is a participant; the plugin never "owns" playback, it only mirrors what a human did last.

| A participant reports…                                   | The plugin must…                                                            |
|-----------------------------------------------------------|-----------------------------------------------------------------------------|
| Pause (state differs from the room)                       | Set room paused at that position; send `Seek`(if >2s apart)+`Pause` to **all peers** |
| Play / Unpause (state differs from the room)              | Set room playing from that position; send `Seek`(if >3.5s apart)+`Unpause` to **all peers** |
| A jump in position not explained by wall-clock (seek)     | Move the room clock to the new position; send `Seek` to **all peers**       |
| Normal heartbeat that drifts > `DriftThresholdSeconds`    | Correct **only that client** with a `Seek` to the group clock (15s cooldown)|
| A buffering stall (position frozen, then resumes)         | Never drag the room back; only the stalled client is corrected              |

Commands the plugin itself sent are *not* user actions. They are recognised with a short
**suppression window** per client (expected pause state / expected position):

* A report that contradicts the command within `StalePlaystateGrace` (1.5s) is a stale in-flight packet → ignored.
* A report that contradicts the command **after** the grace is a genuine user action → cascaded (last initiator wins).
* A report matching the command acknowledges it and immediately re-enables user control.
* A position jump > 6s away from both the previous and the commanded position always counts as a user seek.

## 2. Lifecycle of a room

```mermaid
stateDiagram-v2
    [*] --> PreRollWaiting: joiner sees 4s bumper
    [*] --> BarrierAligning: Launch Together / Auto-Sync / Join
    PreRollWaiting --> BarrierAligning: joiner reaches feature
    BarrierAligning --> Synced: all paused+aligned, or barrier timeout
    Synced --> BarrierAligning: Re-Sync / new joiner
    Synced --> [*]: <=1 participant and nothing pending
```

1. **Barrier start** – every device is paused and seeked to the same frame, then unpaused together.
2. **Synced** – transport cascading (section 1) + drift correction.
3. **Deferred-play watch** – a device that was sent `PlayMedia` but has not reported yet (e.g. an unfocused Chrome
   tab) stays *watched*. On its first report carrying a play time index the plugin re-sends `PlayMedia` at the live
   group position **for that device only**. A device that is already a ready participant is never "absorbed" by a watch.
4. **Detach** – stop / disconnect (10s grace) / switching media removes only that device; survivors keep playing.

## 3. Facts about Jellyfin 12.4 the design depends on

* `PlaybackProgress` with `IsAutomated=true` is server-synthesised (1/s) and ignored. Real client reports
  (pause/unpause/seek events plus ~10s heartbeats) are non-automated.
* `SessionInfo.PlayState.PositionTicks` is **already advanced by the server** every second between real reports, so
  snapshot positions must **not** have wall-clock elapsed added again (this used to inflate positions by up to 15s).
* `LastPlaybackCheckIn` only changes on real client reports.
* Commands go through `SendPlaystateCommand` / `SendPlayCommand` on the session holding the live WebSocket; split
  HTTP/WebSocket sessions are bridged by `SessionResolver`.

## 4. Components

| File | Responsibility |
|------|----------------|
| `Sync/SyncDecisionEngine.cs` | Pure, clock-injected state machine: decides actions from reports |
| `Sync/SyncGroupManager.cs`   | Room registry, session resolution, watches, dispatch of actions |
| `Sync/SessionResolver.cs`    | Bridges split HTTP/WebSocket sessions |
| `Sync/SessionSyncOrchestrator.cs` | Hooks `ISessionManager` events, 1s watchdog (exceptions are logged, never swallowed) |
| `Api/ViceBladeSyncController.cs`, `Web/quickSync.html` | Household Quick-Sync portal and REST API |

## 5. Diagnosing

Set the `Jellyfin.Plugin.ViceBladeSync` logger to `Debug`; every real client report logs the resulting actions:
`ViceBladeSync report <session> (<device>) paused=.. pos=.. -> N action(s): Pause->ab12, ...`.
A report that logs nothing means the session was not in a room (not controllable, snoozed, or no group formed).

## 6. Tests

`dotnet test ViceBladeSync.sln -c Release` – `TransportCascadeTests` encodes the table in section 1.
