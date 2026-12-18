# RoundSoundMimic — Code & Architecture Review Findings

> Findings from static inspection of `RoundSoundMimic` on 2026-12-18 (`dotnet build` was not run during this review).

---

## 1. High-Priority Reliability & Concurrency Issues

### 1.1 Unhandled exceptions in `async void` commands can crash the app
- **Where:**
  - [Services/JellyfinService.cs](Services/JellyfinService.cs#L22-L148), [Services/JellyfinService.cs](Services/JellyfinService.cs#L331-L365)
  - [MainViewModel.cs](MainViewModel.cs#L579-L695), [MainViewModel.cs](MainViewModel.cs#L1201-L1271)
- **Details:** `SendPlaybackCommandAsync`, `SeekAsync`, `SetFavoriteAsync`, `FetchActiveSessionAsync`, and `FetchItemWithUserDataAsync` do not catch `HttpRequestException` or `TaskCanceledException`. In `MainViewModel`, `PrevExecute`, `PlayPauseExecute`, `NextExecute`, `SeekRelativeExecute`, and `ToggleFavoriteExecute` are `async void` with no `try/catch`. Any transient network error during a button click or hotkey raises an unhandled exception on the WPF `Dispatcher` and terminates the process.
- **Suggested fix:** Catch network/timeout exceptions inside `JellyfinService` (or in the ViewModel command handlers) and surface a non-fatal status message.

### 1.2 1-second session probe can stack overlapping HTTP requests
- **Where:**
  - [Services/JellyfinService.cs](Services/JellyfinService.cs#L11) (`private static readonly HttpClient Http = new();`)
  - [MainViewModel.cs](MainViewModel.cs#L1702-L1715) (`OnPlaybackTimerTick` / `ProbeNowPlayingAsync`)
- **Details:** `HttpClient` uses the default 100-second timeout, and `OnPlaybackTimerTick` triggers `ProbeNowPlayingAsync()` every 1 second without an in-flight guard. If the Jellyfin server is unreachable or stalls, requests queue up once per second for up to 100 seconds.
- **Suggested fix:** Set a short `HttpClient.Timeout` (e.g., 5–10 s) and gate `ProbeNowPlayingAsync` with an `_isProbing` flag (or replace `DispatcherTimer` with a `PeriodicTimer` loop).

### 1.3 Capture/Dispose race & PCM bit-depth assumption in `AudioProcessingService`
- **Where:** [Services/AudioProcessingService.cs](Services/AudioProcessingService.cs#L82-L174), [Services/IAudioProcessingService.cs](Services/IAudioProcessingService.cs#L7)
- **Details:**
  - `OnAudioDataAvailable` reads `_capture` and `_capture.WaveFormat` on NAudio's capture thread without a local snapshot or lock against `StopCapture()` (`_capture = null; capture.Dispose();`). Stopping capture mid-callback can throw `NullReferenceException` or `ObjectDisposedException`.
  - The non-IEEE-float branch assumes 16-bit PCM (`BitConverter.ToInt16`), which misinterprets 24-bit or 32-bit integer PCM formats.
  - `OnAudioRecordingStopped` invokes `StartCapture()` on the capture-stopped thread without synchronizing against `StopCapture()`.
  - `IAudioProcessingService.EqValuesUpdated` is non-nullable (`Action<double[]>`), whereas `AudioProcessingService.EqValuesUpdated` is nullable (`Action<double[]>?`).
- **Suggested fix:** Synchronize capture lifecycle with a lock and use local capture/format snapshots inside `OnAudioDataAvailable`; handle 16/24/32-bit PCM explicitly based on `bitsPerSample`; align event nullability.

### 1.4 `MainWindow` event subscription & timer cleanup on close
- **Where:** [MainWindow.xaml.cs](MainWindow.xaml.cs#L130-L183)
- **Details:**
  - `MainWindow` subscribes to singleton `_audioService.EqValuesUpdated += OnEqValuesUpdated;` and starts `_eqTimer`, but `OnClosed` never unsubscribes `EqValuesUpdated` and never stops `_eqTimer`.
  - `UpdateEqAnimation()` is already driven by `_eqTimer` (a UI-thread `DispatcherTimer`), making `Dispatcher.Invoke(...)` inside `OnEqValuesUpdated` redundant.
- **Suggested fix:** Unsubscribe `EqValuesUpdated` and stop `_eqTimer` in `OnClosed`; invoke `_visualizer?.OnEqValuesUpdated()` directly when already on the UI thread (or check `Dispatcher.CheckAccess()`).

---

## 2. Functional & UI Bugs

### 2.1 Progress ring reaches 100% ~3% early
- **Where:** [MainWindow.xaml](MainWindow.xaml#L196-L200), [MainViewModel.cs](MainViewModel.cs#L1058-L1075)
- **Details:** `ProgressRing` is `600×600` with `StrokeThickness="18"`. Because WPF `Ellipse` strokes are inset, the stroke centerline radius is `(600 - 18) / 2 = 291`, not `300`. `UpdateProgressRing()` uses `totalDashUnits = 104.719755` (`2 * π * 300 / 18`) instead of `101.578` (`2 * π * 291 / 18`), causing the progress arc to close completely around 97% of the track.
- **Suggested fix:** Change `totalDashUnits` to `2.0 * Math.PI * 291.0 / 18.0` (`~101.57816`).

### 2.2 Stale `PlayCountText` and `IsFavorite` when user-data fetch fails or returns null
- **Where:** [MainViewModel.cs](MainViewModel.cs#L924-L944)
- **Details:** If `nowPlaying.Id` is non-empty but `FetchItemWithUserDataAsync` returns `null` or `itemWithData.UserData` is `null`, the previous track's `PlayCountText` and `IsFavorite` remain displayed.
- **Suggested fix:** Reset `PlayCountText = string.Empty` and `IsFavorite = false` whenever `itemWithData?.UserData` is null.

### 2.3 Tray balloon suppresses re-playing the same track after idle
- **Where:** [MainViewModel.cs](MainViewModel.cs#L841-L870), [MainViewModel.cs](MainViewModel.cs#L1125-L1131)
- **Details:** When playback stops and the UI transitions to idle, `_lastNotifiedTrackKey` is not cleared. Re-playing the same track later suppresses the tray notification.
- **Suggested fix:** Reset `_lastNotifiedTrackKey = null` when resetting to idle.

### 2.4 Unescaped URL segments & unvalidated `Authorization` header
- **Where:** [Services/JellyfinService.cs](Services/JellyfinService.cs#L17-L20), [Services/JellyfinService.cs](Services/JellyfinService.cs#L75-L130), [Services/JellyfinService.cs](Services/JellyfinService.cs#L311-L336)
- **Details:**
  - `sessionId`, `itemId`, and `userId` are interpolated directly into URLs in `SendPlaybackCommandAsync`, `FetchItemWithUserDataAsync`, `SeekAsync`, `GetArtworkBytesAsync`, and `SendPlayCommandCoreAsync` (whereas `GetLyricsAsync` and `SetFavoriteAsync` use `Uri.EscapeDataString`).
  - `BuildAuthorizationHeader` places `config.ApiKey` inside double quotes without sanitizing quotes or newlines, which throws `FormatException` on `Headers.Add` if invalid characters are pasted into Config.
- **Suggested fix:** Escape all path/query values with `Uri.EscapeDataString` and sanitize/validate `ApiKey` and `ServerUrl` before issuing requests.

### 2.5 Switch volume control from local Windows master to Jellyfin session only
- **Where:** [MainViewModel.cs](MainViewModel.cs#L634-L670), [MainViewModel.cs](MainViewModel.cs#L1273-L1332), [JellyfinModels.cs](JellyfinModels.cs#L54-L58)
- **Details:** `UpdateVolumeFromSession(JellyfinSession? session)` currently ignores `session.PlayState.VolumeLevel` and `session.PlayState.IsMuted`, and instead reads/mutates the local Windows default render device (`MMDeviceEnumerator`).
- **Direction (decided):** Control **Jellyfin session volume only** (do not touch Windows system volume).
- **Suggested fix:**
  - Sync `Volume` and `IsMuted` from `session.PlayState.VolumeLevel` and `session.PlayState.IsMuted` (respecting the manual-change grace window).
  - Send volume/mute commands through `IJellyfinService` against the active session (check `jellyfin-openapi-stable.json` for the session general command endpoints and payload schema), and remove `NAudio.CoreAudioApi` (`MMDeviceEnumerator`) volume manipulation from `MainViewModel`.

### 2.6 Minor resource & UI gating items
- **Undisposed `MemoryStream`:** [MainViewModel.cs](MainViewModel.cs#L1012) creates `new MemoryStream(bytes)` in `LoadAlbumArtAsync` without `using` (safe to dispose right after `image.EndInit()` because `BitmapCacheOption.OnLoad` is set).
- **Per-frame brush allocations:** [Services/VinylVisualizer.cs](Services/VinylVisualizer.cs#L173-L176) allocates an unfrozen `new SolidColorBrush(...)` per spike whenever `scb.Color.G != g`. Mutating an existing unfrozen brush's `.Color` property (or indexing a small pre-frozen palette) avoids frame-by-frame allocations.
- **Button gating mismatch:** [MainWindow.xaml](MainWindow.xaml#L423) binds `IsPlayPauseEnabled` to `FavoriteButton`, leaving `PlayPauseButton`, `PrevButton`, and `NextButton` un-gated during in-flight fetches.

---

## 3. Architecture, Dead Code & Repo Hygiene

- **Split up `MainViewModel.cs` (2,162 lines):** Currently mixes Jellyfin polling/sync, queue management, lyrics fetching/timing, Windows COM volume control, tray balloon throttling, UI namespace imports (`System.Windows.Shapes`, `Controls`, `Media.Effects`, `Data`), and helper types (`RelayCommand`, `RelayCommand<T>`, `QueueEntry`, `LyricsAvailability`, `LyricSet`). Extracting dedicated controllers/services (`LyricsController`, `QueueController`) and moving helper types to their own files will simplify maintenance and testing.
- **Remove dead / leftover code:**
  - `SeekPercent`, `SeekToolTip`, `_seekPercent`, `_isUpdatingSeek`, `_seekRequestGeneration`, and `DebouncedSeekAsync` in [MainViewModel.cs](MainViewModel.cs#L193-L220) (leftover from the removed seek slider; `SeekRelativeExecute` → `DoSeekAsync` is still used by Left/Right keys).
  - Empty `OpenConfigExecute` and `CloseConfigExecute` stubs in [MainViewModel.cs](MainViewModel.cs#L697-L751).
  - Unused `private AppConfig _config = new();` in [MainWindow.xaml.cs](MainWindow.xaml.cs#L37).
- **Cap/rotate diagnostic log:** [StartupLogger.cs](StartupLogger.cs#L7-L15) appends indefinitely to `%TEMP%\RoundSoundMimic_startup_debug.log` with no size cap or rotation.
- **Repository & project config cleanup:**
  - [jellyfin-openapi-stable.json](jellyfin-openapi-stable.json) (~1.96 MB) sits in the repo root unused by runtime or build.
  - [.github/copilot-instructions.md](.github/copilot-instructions.md) still references the removed capsule band/ribbon rule and generic scaffolding checklist items.
  - [RoundSoundMimic.csproj](RoundSoundMimic.csproj#L17-L22) auto-launches `RoundSoundMimic.exe` on every Debug build (`LaunchAfterBuild`) and pins `Microsoft.Extensions.DependencyInjection` `7.0.0` on `net10.0-windows`.
- **Add automated tests:** Pure logic (`BuildLyricSet`, synced lyric line selection, `QueueEntry` matching, `FormatToBrushConverter`, `DescribeTranscodeReason`) currently has no test project.

---

## 4. Suggested Order of Work
1. **Safety & correctness:** `HttpClient.Timeout` + `_isProbing` guard, `try/catch` around `async void` playback/seek/favorite actions, `totalDashUnits = 101.578`, clear stale `PlayCountText`/`IsFavorite` and `_lastNotifiedTrackKey`, and unsubscribe `EqValuesUpdated` + stop `_eqTimer` in `MainWindow.OnClosed`.
2. **Jellyfin-only volume & audio capture stability:** Switch `Volume` / `Mute` to Jellyfin session commands + `PlayState.VolumeLevel`/`IsMuted`, lock/snapshot `_capture` in `AudioProcessingService`, and handle 24/32-bit PCM cleanly.
3. **Cleanup & tests:** Remove dead `SeekPercent`/stub code, separate `MainViewModel` responsibilities, and add a unit test project for lyrics/queue/converters.
