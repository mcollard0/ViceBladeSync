# ViceBladeSync — Jellyfin Server-Side Playback Synchronizer

**ViceBladeSync** is a C# server plugin for **Jellyfin 12.4+** (`.NET 10.0`) that synchronizes media playback across heterogeneous clients—including clients that lack native SyncPlay UI such as **Jellyfin for Android TV (Onn 4K Pro)** alongside **Jellyfin Web / Desktop**, **Android Mobile**, and **iOS Jellyfin Mobile**—by acting as an authoritative server-side `ISessionManager` remote-control orchestrator.

![ViceBladeSync Cinema Pre-Roll Bumper](Jellyfin.Plugin.ViceBladeSync/Assets/preroll-card.png)
*1080p H.264/AAC cinema pre-roll bumper shown when synchronized playback begins.*

## Key Capabilities

- **Zero-UI Auto-Sync (Within 1 Minute):** Optional checkbox (enabled by default) automatically detects when two or more controllable sessions start playing the same media item within 60 seconds of playback position and seamlessly aligns them.
- **Household Quick-Sync Web Portal (`/ViceBladeSync/QuickSync`):** Mobile-friendly control page accessible by any logged-in household user (not just Jellyfin Admins) for 1-tap **"Launch Together"** barrier starts, live room status, and **"Break Sync (Watch Alone)"** 30-minute snooze.
- **Shared Transport Controls with Buffer-Stall Immunity:** Any participant can Pause, Unpause, or manual-Seek. Local timeline jumps are separated from network stalls so a buffering device never drags the room backward. Stopping or losing connection detaches only that client.
- **Anti-Jitter & Echo Loop Protection:**
  - Wall-clock interpolated group clock (`PositionTicks + (UtcNow - LastPlaybackCheckIn)`).
  - Configurable drift threshold (`4.0s` default) + per-session `15s` corrective-seek cooldown to prevent ExoPlayer/AVPlayer I-frame snap death spirals.
  - Per-session Command Suppression Windows (`±3.5s` keyframe tolerance, `5.0s` window) to absorb stale in-flight progress reports.
- **1080p Cinema Pre-Roll Bumper (`IIntroProvider`):** Generates a 4-second Direct-Playable 1080p H.264/AAC ViceBladeSync title card bumper registered invisibly in Jellyfin's database (zero Home Screen library clutter), shown at most once per video per 12-hour watch window.
- **Zero-Glitch On-Screen Toast Messaging:** Uses `ISessionManager.SendMessageCommand` (`DisplayMessage` with `TimeoutMs`) on sync join, barrier alignment, and member dropout (with optional double-pulse on Android TV).

## Building & Testing

```bash
dotnet restore ViceBladeSync.sln
dotnet build ViceBladeSync.sln -c Release
dotnet test ViceBladeSync.sln -c Release
```

## Installing on Jellyfin 12.4

Copy `Jellyfin.Plugin.ViceBladeSync.dll` into `/var/lib/jellyfin/plugins/ViceBladeSync_1.0.0.0/`, ensure ownership matches the `jellyfin` service account, and restart `jellyfin.service`.
